#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// Default WebSocket client implementation backed by <see cref="WebSocketConnection"/>.
    /// </summary>
    public sealed class WebSocketClient : IWebSocketClient, IUtf8TextSender
    {
        private readonly object _sync = new object();
        private readonly IWebSocketTransport _providedTransport;

        // Bound by Create (cloned and validated there); ConnectAsync(uri) connects with them (#1109).
        private readonly WebSocketConnectionOptions _boundOptions;

        private IWebSocketTransport _transport;
        private WebSocketConnection _connection;
        private WebSocketConnectionOptions _options;
        private CancellationTokenSource _listenerCts;
        private Task _listenerTask;

        // #1336: the current connection's OnClosed state (once-only raise, hand-off between its Closed transition and
        // its listener); set with _connection under _sync.
        private ClosedEventGate _closedEventGate;

        // The delivery queue, receive exclusivity and OnMessage dispatch, shared with ResilientWebSocketClient (#1101).
        private readonly WebSocketReceiveFrontEnd _receiver;

        // Inner client of a ResilientWebSocketClient (#1099): no delivery queue and no listener; ReceiveAsync reads
        // the connection's one-message hand-off directly, and the resilient client's pump is its only consumer.
        private readonly bool _passThrough;

        private int _disposed;

        /// <inheritdoc />
        public event Action OnConnected;
        /// <inheritdoc />
        public event Action<WebSocketMessage> OnMessage
        {
            add => _receiver.AddHandler(value);
            remove => _receiver.RemoveHandler(value);
        }

        /// <inheritdoc />
        public event Action<WebSocketException> OnError;
        /// <inheritdoc />
        public event Action<WebSocketCloseCode, string> OnClosed;
        /// <inheritdoc />
        public event Action<WebSocketMetrics> OnMetricsUpdated;
        /// <inheritdoc />
        public event Action<ConnectionQuality> OnConnectionQualityChanged;

        /// <summary>Creates a client that uses the transport registered with <see cref="WebSocketTransportFactory"/>; each connect creates its own transport, which the client disposes (see the lifetime remarks of <see cref="IWebSocketTransport"/>).</summary>
        public WebSocketClient()
            : this(null, null)
        {
        }

        /// <summary>Creates a client over <paramref name="transport"/>; the caller keeps ownership of the transport, and the client never disposes it.</summary>
        public WebSocketClient(IWebSocketTransport transport)
            : this(transport ?? throw new ArgumentNullException(nameof(transport)), null)
        {
        }

        // Used by Create: options already cloned and validated; a null transport means the registered default
        // factory (#1110).
        private WebSocketClient(IWebSocketTransport transport, WebSocketConnectionOptions options, bool passThrough = false)
        {
            _providedTransport = transport;
            _boundOptions = options;
            _passThrough = passThrough;
            _receiver = new WebSocketReceiveFrontEnd(EnsureCanReceive, GetCloseStatus, RaiseError);
        }

        /// <summary>
        /// The inner client of a <see cref="ResilientWebSocketClient"/>: <see cref="ReceiveAsync"/> reads the
        /// connection directly, so the resilient client's delivery queue is the only one holding the receive budget
        /// (#1099). Only <see cref="ReceiveAsync"/> receives; <c>OnMessage</c> and <c>ReceiveAllAsync</c> are not used.
        /// A null transport means the registered default factory.
        /// </summary>
        internal static WebSocketClient CreatePassThrough(IWebSocketTransport transport)
        {
            return new WebSocketClient(transport, null, passThrough: true);
        }

        /// <summary>The current connection (tests and diagnostics).</summary>
        internal WebSocketConnection Connection => Volatile.Read(ref _connection);

        /// <summary>The receive front end and its delivery queue (tests and diagnostics).</summary>
        internal WebSocketReceiveFrontEnd Receiver => _receiver;

        /// <summary>
        /// Validates and clones <paramref name="options"/> and returns a client bound to them: a
        /// <see cref="ResilientWebSocketClient"/> when <see cref="WebSocketConnectionOptions.ReconnectPolicy"/> is
        /// enabled, else a <see cref="WebSocketClient"/>. <see cref="IWebSocketClient.ConnectAsync(Uri, CancellationToken)"/>
        /// connects with the bound options (compression, reconnect policy, headers, limits); options passed to
        /// <see cref="IWebSocketClient.ConnectAsync(Uri, WebSocketConnectionOptions, CancellationToken)"/> replace
        /// them for that connect. Later changes to <paramref name="options"/> do not affect the client.
        /// </summary>
        /// <param name="options">The connection options to bind; null means default options.</param>
        /// <param name="transport">The transport to connect over (the caller keeps ownership); null means the transport registered with <see cref="WebSocketTransportFactory"/>.</param>
        /// <exception cref="ArgumentException">The options are invalid.</exception>
        public static IWebSocketClient Create(
            WebSocketConnectionOptions options = null,
            IWebSocketTransport transport = null)
        {
            var effective = options?.Clone() ?? new WebSocketConnectionOptions();
            effective.Validate();

            // #1109: the options are bound to the client, not only used to choose its type.
            if (effective.ReconnectPolicy != null && effective.ReconnectPolicy.Enabled)
                return new ResilientWebSocketClient(transport, effective);

            // #1110: no transport means the registered default factory, as for the resilient client.
            return new WebSocketClient(transport, effective);
        }

        /// <inheritdoc />
        public WebSocketState State
        {
            get
            {
                var connection = Volatile.Read(ref _connection);
                return connection?.State ?? WebSocketState.None;
            }
        }

        /// <inheritdoc />
        public string SubProtocol
        {
            get
            {
                var connection = Volatile.Read(ref _connection);
                return connection?.SubProtocol;
            }
        }

        /// <inheritdoc />
        public WebSocketMetrics Metrics
        {
            get
            {
                var connection = Volatile.Read(ref _connection);
                return connection?.Metrics ?? default;
            }
        }

        /// <inheritdoc />
        public WebSocketHealthSnapshot Health
        {
            get
            {
                var connection = Volatile.Read(ref _connection);
                return connection?.Health ?? WebSocketHealthSnapshot.Unknown;
            }
        }

        /// <summary>
        /// Connects with the options bound by <see cref="Create"/>, or with default options when the client was
        /// constructed directly.
        /// </summary>
        /// <remarks>
        /// A failed attempt raises <see cref="OnError"/> and <see cref="OnClosed"/> before the returned task
        /// completes, never on the stack of this call, so an <see cref="OnClosed"/> handler may connect again. A
        /// successful one raises <see cref="OnConnected"/> before the task completes, possibly on the stack of this
        /// call, and <see cref="OnMessage"/> and <see cref="OnClosed"/> only after its handlers returned, never on
        /// that stack.
        /// </remarks>
        public Task ConnectAsync(Uri uri, CancellationToken ct = default)
        {
            // #1140: Create already cloned and validated the bound options, and nothing mutates them.
            return ConnectCoreAsync(uri, _boundOptions, optionsFrozen: _boundOptions != null, ct);
        }

        /// <inheritdoc />
        public Task ConnectAsync(Uri uri, WebSocketConnectionOptions options, CancellationToken ct = default)
        {
            return ConnectCoreAsync(uri, options, optionsFrozen: false, ct);
        }

        /// <summary>
        /// Connects with <paramref name="options"/> as they are: the caller made them a validated private copy and
        /// hands them over (the per-attempt options of a <see cref="ResilientWebSocketClient"/>, #1140).
        /// </summary>
        internal Task ConnectWithFrozenOptionsAsync(Uri uri, WebSocketConnectionOptions options, CancellationToken ct)
        {
            if (options == null)
                throw new ArgumentNullException(nameof(options));

            return ConnectCoreAsync(uri, options, optionsFrozen: true, ct);
        }

        private async Task ConnectCoreAsync(
            Uri uri,
            WebSocketConnectionOptions options,
            bool optionsFrozen,
            CancellationToken ct)
        {
            ThrowIfDisposed();

            // #1093: a non-absolute or non-ws/wss URI fails here, before the previous connection is released,
            // any state change or any event.
            WebSocketConnection.ValidateConnectUri(uri);

            // #1140: cloned and validated once, at the public entry point; the copy is passed down from here.
            if (!optionsFrozen)
            {
                options = options?.Clone() ?? new WebSocketConnectionOptions();
                options.Validate();
            }

            if (options.ReconnectPolicy != null && options.ReconnectPolicy.Enabled)
            {
                throw new InvalidOperationException(
                    "ReconnectPolicy is enabled. Use ResilientWebSocketClient for auto-reconnect behavior.");
            }

            WebSocketConnection connection;
            IWebSocketTransport transport;
            BoundedAsyncQueue<WebSocketMessage> queue;
            CancellationTokenSource listenerCts;
            CancellationToken listenerToken;
            ClosedEventGate closedEventGate;
            CancellationTokenSource previousListenerCts;
            Task previousListener;

            lock (_sync)
            {
                EnsureNotConnected();

                if (_connection != null)
                {
                    _connection.StateChanged -= HandleConnectionStateChanged;
                    _connection.Error -= HandleConnectionError;
                    _connection.MetricsUpdated -= HandleConnectionMetricsUpdated;
                    _connection.ConnectionQualityChanged -= HandleConnectionQualityChanged;
                    _connection.Dispose();
                    _connection = null;
                }

                DisposeTransportIfOwned();

                // #208: a new delivery queue per connection; the previous one is released here. The pass-through
                // inner client of a resilient client has none (#1099).
                queue = _passThrough ? null : WebSocketMessageQueue.Create(options);
                WebSocketReceiveFrontEnd.CompleteAndDrain(_receiver.ReplaceQueue(queue), null);

                // #208: the previous listener is canceled (not just disposed) and observed below; it
                // only ever completes the queue it was started with, never the new one.
                previousListenerCts = _listenerCts;
                previousListener = _listenerTask;
                _listenerCts = null;
                _listenerTask = null;

                _options = options;
                listenerCts = new CancellationTokenSource();
                listenerToken = listenerCts.Token;
                _listenerCts = listenerCts;
                closedEventGate = new ClosedEventGate();
                _closedEventGate = closedEventGate;

                connection = new WebSocketConnection();
                connection.StateChanged += HandleConnectionStateChanged;
                connection.Error += HandleConnectionError;
                connection.MetricsUpdated += HandleConnectionMetricsUpdated;
                connection.ConnectionQualityChanged += HandleConnectionQualityChanged;
                _connection = connection;

                // #1570: a factory transport serves this connect only and is disposed by this client; a supplied one
                // is the caller's to dispose.
                transport = _providedTransport ?? CreateDefaultTransport(options.TlsBackend);
                _transport = transport;

                // #1570: Dispose does not take _sync. It sets _disposed and then takes _transport, so one that missed
                // the transport published above is seen here (a full fence on both sides) and it is released now.
                if (Interlocked.CompareExchange(ref _disposed, 0, 0) != 0)
                    DisposeTransportIfOwned();
            }

            // Outside the lock: a canceled listener may resume inline and run user callbacks.
            CancelQuietly(previousListenerCts);

            try
            {
                ThrowIfDisposed();

                // #1099: the connection's queue is a one-message hand-off; the delivery queue holds the budget.
                await connection.ConnectAsync(
                    uri,
                    transport,
                    WebSocketReceiveFrontEnd.CreateConnectionOptions(options),
                    ct).ConfigureAwait(false);
            }
            catch
            {
                await ObservePreviousListenerAsync(previousListener, previousListenerCts).ConfigureAwait(false);
                await CleanupAfterFailedConnectAsync(connection, queue, listenerCts, closedEventGate).ConfigureAwait(false);
                throw;
            }

            // The previous listener is canceled and its connection disposed, so it ends promptly;
            // awaiting it keeps its last OnMessage ahead of this connection's OnConnected.
            await ObservePreviousListenerAsync(previousListener, previousListenerCts).ConfigureAwait(false);

            // #1652: the listener is published first, so a close or reconnect from an OnConnected handler stops and
            // awaits it, but it receives nothing until those handlers returned (or it is canceled).
            TaskCompletionSource<bool> connectedRaised = null;
            if (!_passThrough)
            {
                connectedRaised = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var listenerTask = RunReceiveListenerAsync(
                    connection, queue, options.DeliverPooledMessages, closedEventGate, connectedRaised, listenerToken);
                lock (_sync)
                {
                    if (ReferenceEquals(_listenerCts, listenerCts))
                        _listenerTask = listenerTask;
                }
            }

            // #1116: a throwing handler does not turn the completed connect into a failure.
            WebSocketCallbacks.Invoke(OnConnected, "[TurboHTTP] A WebSocket OnConnected handler threw.");
            connectedRaised?.TrySetResult(true);
        }

        /// <inheritdoc />
        public Task SendAsync(string message, CancellationToken ct = default)
        {
            try
            {
                ThrowIfDisposed();

                if (message == null)
                    throw new ArgumentNullException(nameof(message));

                return RequireSendableConnection().SendTextAsync(message, ct);
            }
            catch (Exception ex)
            {
                // Not async, so a pending send boxes no state machine here (#1120); the task still reports the failure.
                return Task.FromException(ex);
            }
        }

        /// <inheritdoc />
        Task IUtf8TextSender.SendUtf8TextAsync(ReadOnlyMemory<byte> utf8Text, CancellationToken ct)
        {
            try
            {
                ThrowIfDisposed();

                return RequireSendableConnection().SendTextAsync(utf8Text, ct);
            }
            catch (Exception ex)
            {
                return Task.FromException(ex);
            }
        }

        /// <inheritdoc />
        public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            try
            {
                ThrowIfDisposed();

                return RequireSendableConnection().SendBinaryAsync(data, ct);
            }
            catch (Exception ex)
            {
                return Task.FromException(ex);
            }
        }

        /// <inheritdoc />
        public Task SendAsync(byte[] data, CancellationToken ct = default)
        {
            if (data == null)
                throw new ArgumentNullException(nameof(data));

            return SendAsync(new ReadOnlyMemory<byte>(data), ct);
        }

        /// <inheritdoc />
        public ValueTask<WebSocketMessage> ReceiveAsync(CancellationToken ct = default)
        {
            return _passThrough ? ReceiveFromConnectionAsync(ct) : _receiver.ReceiveAsync(ct);
        }

        /// <inheritdoc />
        public IAsyncEnumerable<WebSocketMessage> ReceiveAllAsync(CancellationToken ct = default)
        {
            ThrowIfDisposed();

            var state = State;
            if (state != WebSocketState.Open &&
                state != WebSocketState.Closing &&
                state != WebSocketState.Closed)
            {
                throw new InvalidOperationException(
                    "ReceiveAllAsync requires Open, Closing, or Closed state. Current state: " + state + ".");
            }

            return _receiver.ReceiveAll(ct);
        }

        /// <summary>
        /// Runs before every receive. Closed is not an error by itself (#217): messages received before the
        /// peer's close frame stay readable; the queue the listener completes after them then reports
        /// ConnectionClosed.
        /// </summary>
        private void EnsureCanReceive()
        {
            ThrowIfDisposed();

            var state = State;
            if (state != WebSocketState.Open &&
                state != WebSocketState.Closing &&
                state != WebSocketState.Closed)
            {
                throw new InvalidOperationException(
                    "ReceiveAsync requires Open, Closing, or Closed state. Current state: " + state + ".");
            }
        }

        private WebSocketCloseStatus? GetCloseStatus()
        {
            return Volatile.Read(ref _connection)?.CloseStatus;
        }

        // Pass-through (#1099): the connection reports ConnectionClosed with its close status after its queue drains.
        private ValueTask<WebSocketMessage> ReceiveFromConnectionAsync(CancellationToken ct)
        {
            ThrowIfDisposed();

            var connection = Volatile.Read(ref _connection);
            if (connection == null)
                throw new InvalidOperationException("ReceiveAsync requires Open, Closing, or Closed state. Current state: None.");

            return connection.ReceiveAsync(ct);
        }

        /// <inheritdoc />
        public async Task CloseAsync(
            WebSocketCloseCode code = WebSocketCloseCode.NormalClosure,
            string reason = null,
            CancellationToken ct = default)
        {
            ThrowIfDisposed();

            WebSocketConnection connection;
            ClosedEventGate closedEventGate;
            lock (_sync)
            {
                connection = _connection;
                closedEventGate = _closedEventGate;
            }

            if (connection == null)
                return;

            await connection.CloseAsync(code, reason, ct).ConfigureAwait(false);

            await StopListenerAsync().ConfigureAwait(false);

            // #1117: the stopped listener never forwards what is left in the connection's hand-off queue, so its
            // pooled buffers go back now. A pass-through client (#1099) leaves the queue to its reader.
            if (!_passThrough)
                connection.DrainReceiveQueue();

            RaiseClosedFromConnection(connection, closedEventGate);
        }

        /// <inheritdoc />
        public void Abort()
        {
            WebSocketConnection connection;
            ClosedEventGate closedEventGate;
            lock (_sync)
            {
                connection = _connection;
                closedEventGate = _closedEventGate;
            }

            if (connection == null)
                return;

            connection.Abort();

            // A local abort has no Close frame to order behind (#1336): OnClosed is raised before Abort returns, also
            // when the Closed transition deferred it to a listener that is still inside OnMessage.
            RaiseClosedFromConnection(connection, closedEventGate);
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
                return;

            CancelQuietly(Volatile.Read(ref _listenerCts));

            var connection = Interlocked.Exchange(ref _connection, null);
            if (connection != null)
            {
                connection.StateChanged -= HandleConnectionStateChanged;
                connection.Error -= HandleConnectionError;
                connection.MetricsUpdated -= HandleConnectionMetricsUpdated;
                connection.ConnectionQualityChanged -= HandleConnectionQualityChanged;
                connection.Dispose();
            }

            DisposeTransportIfOwned();
            CompleteAndDrainQueue(new ObjectDisposedException(nameof(WebSocketClient)));
            _listenerCts?.Dispose();
            _listenerCts = null;
        }

        /// <inheritdoc />
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
                return;

            CancelQuietly(Volatile.Read(ref _listenerCts));

            var connection = Interlocked.Exchange(ref _connection, null);
            if (connection != null)
            {
                connection.StateChanged -= HandleConnectionStateChanged;
                connection.Error -= HandleConnectionError;
                connection.MetricsUpdated -= HandleConnectionMetricsUpdated;
                connection.ConnectionQualityChanged -= HandleConnectionQualityChanged;
            }

            try
            {
                if (connection != null)
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                await StopListenerAsync().ConfigureAwait(false);
                DisposeTransportIfOwned();
                CompleteAndDrainQueue(new ObjectDisposedException(nameof(WebSocketClient)));
                _listenerCts?.Dispose();
                _listenerCts = null;
            }
        }

        /// <summary>
        /// Pumps <paramref name="connection"/> into <paramref name="queue"/>, the queue created with it
        /// (#208): a listener outliving a reconnect never touches the next connection's queue. Its end is the
        /// listener's arrival at <paramref name="closedEventGate"/> (#1336): an OnClosed the Closed transition
        /// deferred is raised here, after the last OnMessage. It starts on the thread pool, once
        /// <paramref name="connectedRaised"/> completes or <paramref name="ct"/> is canceled, so OnConnected comes
        /// before OnMessage and before a deferred OnClosed (#1652).
        /// </summary>
        private async Task RunReceiveListenerAsync(
            WebSocketConnection connection,
            BoundedAsyncQueue<WebSocketMessage> queue,
            bool deliverPooledMessages,
            ClosedEventGate closedEventGate,
            TaskCompletionSource<bool> connectedRaised,
            CancellationToken ct)
        {
            WebSocketException completionError = null;
            try
            {
                // The hop comes first: with ct already canceled the wait below does not suspend, and the rest would
                // run on the ConnectAsync caller's stack. Cancellation ends the wait because an OnConnected handler
                // may block on a CloseAsync that awaits this listener.
                await new ThreadPoolHop();
                using (ct.Register(
                    static state => ((TaskCompletionSource<bool>)state).TrySetResult(true),
                    connectedRaised))
                {
                    await connectedRaised.Task.ConfigureAwait(false);
                }

                closedEventGate.MarkListenerStarted();

                // #1336: while the pump waits for room in the pull queue (no OnMessage handler took the message),
                // the listener is away from the gate, so a deferred OnClosed is not held behind a queue that only
                // a puller drains (a handler removed, or added, after the Closed transition deferred it).
                completionError = await _receiver.PumpAsync(
                        connection.ReceiveAsync,
                        queue,
                        deliverPooledMessages,
                        null,
                        ct,
                        waiting =>
                        {
                            if (waiting)
                            {
                                if (closedEventGate.ListenerLeave())
                                    RaiseClosedFromConnection(connection, closedEventGate);
                            }
                            else
                            {
                                closedEventGate.ListenerReturn();
                            }
                        })
                    .ConfigureAwait(false);
            }
            finally
            {
                queue.Complete(completionError);
                if (closedEventGate.ListenerLeave())
                    RaiseClosedFromConnection(connection, closedEventGate);
            }
        }

        private void HandleConnectionStateChanged(WebSocketConnection connection, WebSocketState state)
        {
            if (state != WebSocketState.Closed)
                return;

            // #208: only the current connection raises OnClosed. A replaced connection's late event
            // (already dispatched when it was unsubscribed) is stale.
            ClosedEventGate closedEventGate;
            lock (_sync)
            {
                if (!ReferenceEquals(_connection, connection))
                    return;

                closedEventGate = _closedEventGate;
            }

            // The queue is not completed here (#217): the listener may still hold a message it took from
            // the connection ahead of the close. It completes the queue itself once the connection's
            // drained queue reports the close.
            // #1336: with OnMessage handlers subscribed, the listener may still be raising OnMessage for data
            // frames that arrived ahead of the Close frame (RFC 6455 section 7.1.4: the close comes after them),
            // so OnClosed waits for the listener's end; whichever of the two arrives second raises it. A pull
            // consumer's messages stay readable after OnClosed (#217), so it is raised at once then: the listener
            // may be waiting on a full queue that only the consumer drains.
            // #1652: until the listener started, OnConnected is still to come (or the connect failed), so OnClosed
            // is left to the listener (or the failed connect's cleanup) for a pull consumer too.
            if (!_passThrough &&
                (_receiver.HasMessageHandlers || !closedEventGate.ListenerStarted) &&
                !closedEventGate.Arrive())
            {
                return;
            }

            RaiseClosedFromConnection(connection, closedEventGate);
        }

        private void HandleConnectionError(WebSocketConnection connection, Exception error)
        {
            var wsError = error as WebSocketException ??
                new WebSocketException(WebSocketError.ConnectionClosed, error?.Message ?? "WebSocket error.", error);

            RaiseError(wsError);
        }

        private void RaiseError(WebSocketException error)
        {
            WebSocketCallbacks.Invoke(OnError, error, "[TurboHTTP] A WebSocket OnError handler threw.");
        }

        private void HandleConnectionMetricsUpdated(WebSocketConnection connection, WebSocketMetrics metrics)
        {
            WebSocketCallbacks.Invoke(OnMetricsUpdated, metrics, "[TurboHTTP] A WebSocket OnMetricsUpdated handler threw.");
        }

        private void HandleConnectionQualityChanged(WebSocketConnection connection, ConnectionQuality quality)
        {
            WebSocketCallbacks.Invoke(
                OnConnectionQualityChanged,
                quality,
                "[TurboHTTP] A WebSocket OnConnectionQualityChanged handler threw.");
        }

        /// <summary>
        /// Raises OnClosed for <paramref name="connection"/> once (its <paramref name="closedEventGate"/>). The flag
        /// belongs to the connect attempt, so a deferred OnClosed of a connection a new ConnectAsync replaced is still
        /// raised once (ahead of the new OnConnected: ConnectAsync awaits the previous listener) and never suppresses
        /// or doubles the new connection's.
        /// </summary>
        private void RaiseClosedFromConnection(WebSocketConnection connection, ClosedEventGate closedEventGate)
        {
            if (!closedEventGate.TryClaimRaise())
                return;

            var status = connection.CloseStatus ??
                new WebSocketCloseStatus(WebSocketCloseCode.AbnormalClosure);

            WebSocketCallbacks.Invoke(
                OnClosed,
                status.Code,
                status.Reason,
                "[TurboHTTP] A WebSocket OnClosed handler threw.");
        }

        /// <summary>
        /// The connection to send on. Sending before a connect completed (None, Connecting) is a usage error; a
        /// connection that is closing or closed fails with <see cref="WebSocketError.ConnectionClosed"/> and its
        /// close status, as the connection itself does when the close lands after this check (#1113, #84).
        /// </summary>
        private WebSocketConnection RequireSendableConnection()
        {
            var connection = Volatile.Read(ref _connection);
            var state = connection?.State ?? WebSocketState.None;
            if (state == WebSocketState.None || state == WebSocketState.Connecting)
            {
                throw new InvalidOperationException(
                    "SendAsync requires Open state. Current state: " + state + ".");
            }

            if (state != WebSocketState.Open)
            {
                var status = connection.CloseStatus;
                throw new WebSocketException(
                    WebSocketError.ConnectionClosed,
                    "WebSocket connection is closed.",
                    null,
                    status?.Code,
                    status?.Reason);
            }

            return connection;
        }

        private void EnsureNotConnected()
        {
            var connection = _connection;
            if (connection == null)
                return;

            var state = connection.State;
            if (state != WebSocketState.None && state != WebSocketState.Closed)
            {
                throw new InvalidOperationException(
                    "Client is already connected or connecting. Current state: " + state + ".");
            }
        }

        private async Task CleanupAfterFailedConnectAsync(
            WebSocketConnection failedConnection,
            BoundedAsyncQueue<WebSocketMessage> queue,
            CancellationTokenSource listenerCts,
            ClosedEventGate closedEventGate)
        {
            if (failedConnection == null)
                return;

            // #1336: no listener runs for a failed connect, so its arrival is made here; an OnClosed the Closed
            // transition deferred is raised now (before the release below, as one it did not defer was).
            if (closedEventGate.Arrive())
            {
                // #1648: this can still be the ConnectAsync caller's stack: the connection failed on another thread
                // before ConnectCoreAsync awaited its task, so the await did not suspend.
                await new ThreadPoolHop();
                RaiseClosedFromConnection(failedConnection, closedEventGate);
            }

            failedConnection.StateChanged -= HandleConnectionStateChanged;
            failedConnection.Error -= HandleConnectionError;
            failedConnection.MetricsUpdated -= HandleConnectionMetricsUpdated;
            failedConnection.ConnectionQualityChanged -= HandleConnectionQualityChanged;

            try
            {
                await failedConnection.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Best effort cleanup for failed connect path.
            }

            // A reconnect from OnClosed of this failed attempt may already own the fields: only this
            // attempt's own state is released then. The transport goes under the lock too (as in
            // ConnectCoreAsync), so a ConnectAsync on another thread never has its new transport disposed here.
            lock (_sync)
            {
                if (ReferenceEquals(_connection, failedConnection))
                {
                    _connection = null;
                    DisposeTransportIfOwned();
                }

                if (ReferenceEquals(_listenerCts, listenerCts))
                    _listenerCts = null;
            }

            CompleteAndDrainQueue(queue, null);
            listenerCts.Dispose();
        }

        private static async Task ObservePreviousListenerAsync(
            Task previousListener,
            CancellationTokenSource previousListenerCts)
        {
            if (previousListener != null)
            {
                try
                {
                    await previousListener.ConfigureAwait(false);
                }
                catch
                {
                    // Listener faults are surfaced via OnError / terminal state.
                }
            }

            previousListenerCts?.Dispose();
        }

        private static void CancelQuietly(CancellationTokenSource cts)
        {
            if (cts == null)
                return;

            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already released by a concurrent close/dispose path.
            }
        }

        private void DisposeTransportIfOwned()
        {
            // A supplied transport is the caller's. The exchange makes the disposal of a factory transport once-only.
            if (_providedTransport == null)
                Interlocked.Exchange(ref _transport, null)?.Dispose();
        }

        private void CompleteAndDrainQueue(Exception error)
        {
            _receiver.CompleteAndDrain(error);
        }

        private static void CompleteAndDrainQueue(BoundedAsyncQueue<WebSocketMessage> queue, Exception error)
        {
            WebSocketReceiveFrontEnd.CompleteAndDrain(queue, error);
        }

        private async Task StopListenerAsync()
        {
            CancellationTokenSource listenerCts;
            Task listenerTask;
            lock (_sync)
            {
                listenerCts = _listenerCts;
                listenerTask = _listenerTask;
                _listenerTask = null;
            }

            CancelQuietly(listenerCts);

            if (listenerTask == null)
                return;

            try
            {
                await listenerTask.ConfigureAwait(false);
            }
            catch
            {
                // Listener faults are surfaced via OnError / terminal state.
            }
        }

        /// <summary>
        /// #1336: one per connect attempt. Its two parties are the connection's Closed transition (when it defers
        /// OnClosed) and the attempt's listener (or the failed connect that never starts one); the second to
        /// arrive raises OnClosed, so OnClosed follows every OnMessage of the connection. The listener arrives
        /// when it ends, and also for the time it waits on a full pull queue (it returns, when the gate has not
        /// fired, once the wait ends). It also holds the attempt's once-only OnClosed flag.
        /// </summary>
        private sealed class ClosedEventGate
        {
            private int _arrivals;
            private int _raised;
            private int _listenerStarted;

            // Owned by the listener's sequential flow (pump callbacks, then its finally): never shared.
            private bool _listenerArrived;

            /// <summary>False until the listener may raise events, which is after OnConnected (#1652).</summary>
            internal bool ListenerStarted => Volatile.Read(ref _listenerStarted) != 0;

            internal void MarkListenerStarted()
            {
                Volatile.Write(ref _listenerStarted, 1);
            }

            /// <summary>Records one party; true for the second, which raises OnClosed.</summary>
            internal bool Arrive()
            {
                return Interlocked.Increment(ref _arrivals) == 2;
            }

            /// <summary>
            /// The listener's arrival: when it ends or starts waiting on a full pull queue. Idempotent while it
            /// is away; true when it is the second party, which raises OnClosed.
            /// </summary>
            internal bool ListenerLeave()
            {
                if (_listenerArrived)
                    return false;

                _listenerArrived = true;
                return Arrive();
            }

            /// <summary>
            /// The listener is back from a pull-queue wait: its arrival is withdrawn unless the gate already
            /// fired (then OnClosed was raised and nothing is left to order).
            /// </summary>
            internal void ListenerReturn()
            {
                if (_listenerArrived && Interlocked.CompareExchange(ref _arrivals, 0, 1) == 1)
                    _listenerArrived = false;
            }

            /// <summary>True for the first caller only: OnClosed is raised once per connect attempt.</summary>
            internal bool TryClaimRaise()
            {
                return Interlocked.CompareExchange(ref _raised, 1, 0) == 0;
            }
        }

        private static IWebSocketTransport CreateDefaultTransport(TlsBackend tlsBackend)
        {
            return WebSocketTransportFactory.Create(tlsBackend);
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(WebSocketClient));
        }
    }
}
