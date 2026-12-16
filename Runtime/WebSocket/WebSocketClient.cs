#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// Default WebSocket client implementation backed by <see cref="WebSocketConnection"/>.
    /// </summary>
    public sealed class WebSocketClient : IWebSocketClient
    {
        private readonly object _sync = new object();
        private readonly IWebSocketTransport _providedTransport;

        // Bound by Create (cloned and validated there); ConnectAsync(uri) connects with them (#1109).
        private readonly WebSocketConnectionOptions _boundOptions;

        private IWebSocketTransport _transport;
        private bool _ownsTransport;
        private WebSocketConnection _connection;
        private WebSocketConnectionOptions _options;
        private BoundedAsyncQueue<WebSocketMessage> _messageQueue;
        private CancellationTokenSource _listenerCts;
        private Task _listenerTask;

        private int _disposed;
        private int _receiveInProgress;
        private int _receiveAllInProgress;
        private int _closeEventRaised;

        /// <inheritdoc />
        public event Action OnConnected;
        /// <inheritdoc />
        public event Action<WebSocketMessage> OnMessage;
        /// <inheritdoc />
        public event Action<WebSocketException> OnError;
        /// <inheritdoc />
        public event Action<WebSocketCloseCode, string> OnClosed;
        /// <inheritdoc />
        public event Action<WebSocketMetrics> OnMetricsUpdated;
        /// <inheritdoc />
        public event Action<ConnectionQuality> OnConnectionQualityChanged;

        /// <summary>Creates a client that uses the transport registered with <see cref="WebSocketTransportFactory"/>; that transport is created at connect and disposed by the client.</summary>
        public WebSocketClient()
        {
        }

        /// <summary>Creates a client over <paramref name="transport"/>; the caller keeps ownership of the transport.</summary>
        public WebSocketClient(IWebSocketTransport transport)
        {
            _providedTransport = transport ?? throw new ArgumentNullException(nameof(transport));
        }

        // Used by Create: options already cloned and validated; a null transport means the registered default
        // factory (#1110).
        private WebSocketClient(IWebSocketTransport transport, WebSocketConnectionOptions options)
        {
            _providedTransport = transport;
            _boundOptions = options;
        }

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
        public Task ConnectAsync(Uri uri, CancellationToken ct = default)
        {
            return ConnectAsync(uri, _boundOptions, ct);
        }

        /// <inheritdoc />
        public async Task ConnectAsync(Uri uri, WebSocketConnectionOptions options, CancellationToken ct = default)
        {
            ThrowIfDisposed();

            if (uri == null)
                throw new ArgumentNullException(nameof(uri));

            options = options?.Clone() ?? new WebSocketConnectionOptions();
            options.Validate();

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

                if (_ownsTransport)
                    DisposeTransportIfOwned();

                CompleteAndDrainQueue(null);

                // #208: the previous listener is canceled (not just disposed) and observed below; it
                // only ever completes the queue it was started with, never the new one.
                previousListenerCts = _listenerCts;
                previousListener = _listenerTask;
                _listenerCts = null;
                _listenerTask = null;

                _options = options;
                queue = WebSocketMessageQueue.Create(options);
                Volatile.Write(ref _messageQueue, queue);
                listenerCts = new CancellationTokenSource();
                listenerToken = listenerCts.Token;
                _listenerCts = listenerCts;
                _closeEventRaised = 0;

                connection = new WebSocketConnection();
                connection.StateChanged += HandleConnectionStateChanged;
                connection.Error += HandleConnectionError;
                connection.MetricsUpdated += HandleConnectionMetricsUpdated;
                connection.ConnectionQualityChanged += HandleConnectionQualityChanged;
                _connection = connection;

                if (_providedTransport != null)
                {
                    transport = _providedTransport;
                    _ownsTransport = false;
                }
                else
                {
                    transport = CreateDefaultTransport(options.TlsBackend);
                    _ownsTransport = true;
                }

                _transport = transport;
            }

            // Outside the lock: a canceled listener may resume inline and run user callbacks.
            CancelQuietly(previousListenerCts);

            try
            {
                await connection.ConnectAsync(uri, transport, options, ct).ConfigureAwait(false);
            }
            catch
            {
                await ObservePreviousListenerAsync(previousListener, previousListenerCts).ConfigureAwait(false);
                await CleanupAfterFailedConnectAsync(connection, queue, listenerCts).ConfigureAwait(false);
                throw;
            }

            // The previous listener is canceled and its connection disposed, so it ends promptly;
            // awaiting it keeps its last OnMessage ahead of this connection's OnConnected.
            await ObservePreviousListenerAsync(previousListener, previousListenerCts).ConfigureAwait(false);

            var listenerTask = RunReceiveListenerAsync(connection, queue, listenerToken);
            lock (_sync)
            {
                if (ReferenceEquals(_listenerCts, listenerCts))
                    _listenerTask = listenerTask;
            }

            // #1116: a throwing handler does not turn the completed connect into a failure.
            WebSocketCallbacks.Invoke(OnConnected, "[TurboHTTP] A WebSocket OnConnected handler threw.");
        }

        /// <inheritdoc />
        public async Task SendAsync(string message, CancellationToken ct = default)
        {
            ThrowIfDisposed();

            if (message == null)
                throw new ArgumentNullException(nameof(message));

            await RequireSendableConnection().SendTextAsync(message, ct).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            ThrowIfDisposed();

            await RequireSendableConnection().SendBinaryAsync(data, ct).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public Task SendAsync(byte[] data, CancellationToken ct = default)
        {
            if (data == null)
                throw new ArgumentNullException(nameof(data));

            return SendAsync(new ReadOnlyMemory<byte>(data), ct);
        }

        /// <inheritdoc />
        public async ValueTask<WebSocketMessage> ReceiveAsync(CancellationToken ct = default)
        {
            return await ReceiveCoreAsync(ct, fromAsyncEnumerable: false).ConfigureAwait(false);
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

            if (Interlocked.CompareExchange(ref _receiveAllInProgress, 1, 0) != 0)
                throw new InvalidOperationException("Concurrent ReceiveAllAsync calls are not supported.");

            if (Volatile.Read(ref _receiveInProgress) != 0)
            {
                Interlocked.Exchange(ref _receiveAllInProgress, 0);
                throw new InvalidOperationException("ReceiveAllAsync cannot start while ReceiveAsync is in progress.");
            }

            return new WebSocketAsyncEnumerable(
                token => ReceiveCoreAsync(token, fromAsyncEnumerable: true),
                () => Interlocked.Exchange(ref _receiveAllInProgress, 0),
                ct);
        }

        private async ValueTask<WebSocketMessage> ReceiveCoreAsync(CancellationToken ct, bool fromAsyncEnumerable)
        {
            ThrowIfDisposed();

            // Closed is not an error by itself (#217): messages received before the peer's close frame
            // stay readable; the queue the listener completes after them then reports ConnectionClosed.
            var state = State;
            if (state != WebSocketState.Open &&
                state != WebSocketState.Closing &&
                state != WebSocketState.Closed)
            {
                throw new InvalidOperationException(
                    "ReceiveAsync requires Open, Closing, or Closed state. Current state: " + state + ".");
            }

            if (!fromAsyncEnumerable && Volatile.Read(ref _receiveAllInProgress) != 0)
                throw new InvalidOperationException("ReceiveAsync cannot run while ReceiveAllAsync is active.");

            if (Interlocked.CompareExchange(ref _receiveInProgress, 1, 0) != 0)
                throw new InvalidOperationException("Concurrent ReceiveAsync calls are not supported.");

            try
            {
                return await Volatile.Read(ref _messageQueue).DequeueAsync(ct).ConfigureAwait(false);
            }
            catch (AsyncQueueCompletedException ex)
            {
                var connection = Volatile.Read(ref _connection);
                WebSocketCloseStatus? status = connection?.CloseStatus;

                throw new WebSocketException(
                    WebSocketError.ConnectionClosed,
                    "WebSocket connection is closed.",
                    ex,
                    status?.Code,
                    status?.Reason);
            }
            finally
            {
                Interlocked.Exchange(ref _receiveInProgress, 0);
            }
        }

        /// <inheritdoc />
        public async Task CloseAsync(
            WebSocketCloseCode code = WebSocketCloseCode.NormalClosure,
            string reason = null,
            CancellationToken ct = default)
        {
            ThrowIfDisposed();

            var connection = Volatile.Read(ref _connection);
            if (connection == null)
                return;

            await connection.CloseAsync(code, reason, ct).ConfigureAwait(false);

            await StopListenerAsync().ConfigureAwait(false);
            RaiseClosedFromConnection(connection);
        }

        /// <inheritdoc />
        public void Abort()
        {
            var connection = Volatile.Read(ref _connection);
            connection?.Abort();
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
        /// (#208): a listener outliving a reconnect never touches the next connection's queue.
        /// </summary>
        private async Task RunReceiveListenerAsync(
            WebSocketConnection connection,
            BoundedAsyncQueue<WebSocketMessage> queue,
            CancellationToken ct)
        {
            Exception completionError = null;

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    WebSocketMessage message = await connection.ReceiveAsync(ct).ConfigureAwait(false);

                    var messageHandler = OnMessage;
                    if (messageHandler == null)
                    {
                        // Pull-only consumer: lossless, the puller drives backpressure.
                        try
                        {
                            await queue.EnqueueAsync(message, ct).ConfigureAwait(false);
                        }
                        catch
                        {
                            message.Dispose();
                            throw;
                        }

                        continue;
                    }

                    // Handlers subscribed: never wait on the pull queue, or an event-only consumer stalls
                    // this listener and, behind it, the connection read loop (#78). The copy is taken
                    // before the original is published to a puller that may dispose it.
                    var detachedCopy = PublishDroppingOldest(queue, message);
                    RaiseMessage(messageHandler, detachedCopy);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Expected during close/dispose.
            }
            catch (AsyncQueueCompletedException ex)
            {
                completionError = ex;
            }
            catch (WebSocketException ex)
            {
                completionError = ex;
            }
            catch (ObjectDisposedException) when (ct.IsCancellationRequested)
            {
                // Expected during disposal.
            }
            catch (Exception ex)
            {
                completionError = new WebSocketException(
                    WebSocketError.ReceiveFailed,
                    "WebSocket receive loop failed.",
                    ex);
            }
            finally
            {
                queue.Complete(completionError);
            }
        }

        /// <summary>
        /// Takes the detached copy for <c>OnMessage</c>, then hands the pooled original to the pull queue
        /// without waiting (drop-oldest). Every path disposes the original or the dropped message once.
        /// </summary>
        internal static WebSocketMessage PublishDroppingOldest(
            BoundedAsyncQueue<WebSocketMessage> queue,
            WebSocketMessage message)
        {
            WebSocketMessage detachedCopy;
            try
            {
                detachedCopy = WebSocketMessage.CreateDetachedCopy(message);
                queue.EnqueueDropOldest(message, DisposeDroppedMessage);
            }
            catch
            {
                message.Dispose();
                throw;
            }

            return detachedCopy;
        }

        private static readonly Action<WebSocketMessage> DisposeDroppedMessage = DisposeDropped;

        private static void DisposeDropped(WebSocketMessage dropped)
        {
            dropped?.Dispose();
        }

        private void RaiseMessage(Action<WebSocketMessage> messageHandler, WebSocketMessage detachedCopy)
        {
            try
            {
                messageHandler(detachedCopy);
            }
            catch (Exception ex)
            {
                var error = new WebSocketException(
                    WebSocketError.ReceiveFailed,
                    "WebSocket OnMessage callback failed.",
                    ex);

                RaiseError(error);
            }
        }

        private void HandleConnectionStateChanged(WebSocketConnection connection, WebSocketState state)
        {
            if (state != WebSocketState.Closed)
                return;

            // #208: only the current connection raises OnClosed. A replaced connection's late event
            // (already dispatched when it was unsubscribed) is stale.
            lock (_sync)
            {
                if (!ReferenceEquals(_connection, connection))
                    return;
            }

            // The queue is not completed here (#217): the listener may still hold a message it took from
            // the connection ahead of the close. It completes the queue itself once the connection's
            // drained queue reports the close.
            RaiseClosedFromConnection(connection);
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

        private void RaiseClosedFromConnection(WebSocketConnection connection)
        {
            if (Interlocked.CompareExchange(ref _closeEventRaised, 1, 0) != 0)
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
            CancellationTokenSource listenerCts)
        {
            if (failedConnection == null)
                return;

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
            // attempt's own state is released then.
            bool current;
            lock (_sync)
            {
                current = ReferenceEquals(_connection, failedConnection);
                if (current)
                    _connection = null;
                if (ReferenceEquals(_listenerCts, listenerCts))
                    _listenerCts = null;
            }

            if (current)
                DisposeTransportIfOwned();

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
            if (!_ownsTransport)
                return;

            var transport = Interlocked.Exchange(ref _transport, null);
            _ownsTransport = false;
            transport?.Dispose();
        }

        private void CompleteAndDrainQueue(Exception error)
        {
            CompleteAndDrainQueue(Volatile.Read(ref _messageQueue), error);
        }

        private static void CompleteAndDrainQueue(BoundedAsyncQueue<WebSocketMessage> queue, Exception error)
        {
            if (queue == null)
                return;

            queue.Complete(error);
            queue.Drain(static message => message?.Dispose());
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
