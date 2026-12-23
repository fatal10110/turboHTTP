using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// IWebSocketClient wrapper with automatic reconnect support.
    /// </summary>
    public sealed class ResilientWebSocketClient : IWebSocketClient, IWebSocketReconnectEvents, IUtf8TextSender
    {
        private readonly object _sync = new object();
        private readonly IWebSocketTransport _providedTransport;

        // Bound by WebSocketClient.Create (cloned and validated there); ConnectAsync(uri) connects with them (#1109).
        private readonly WebSocketConnectionOptions _boundOptions;

        private Uri _uri;
        private WebSocketConnectionOptions _options;
        private IWebSocketClient _client;
        // Guarded by _sync: every read, swap and dispose of the session's lifecycle source takes the lock (#1103).
        private CancellationTokenSource _lifecycleCts;

        // Published with Volatile.Write by the connect path and taken with Interlocked by StopReceivePumpAsync and
        // ConnectAsync, so a close on another thread sees the pump the connect path started (#1108).
        private Task _receivePumpTask;

        // The session's delivery queue (swapped by ConnectAsync under _sync), receive exclusivity and OnMessage
        // dispatch, shared with WebSocketClient (#1101). It is the only queue holding the receive budget: the inner
        // client is a pass-through over its connection's one-message hand-off (#1099).
        private readonly WebSocketReceiveFrontEnd _receiver;

        private int _disposed;
        private int _manualClose;
        private int _reconnectLoopActive;
        private int _closedEventRaised;

        // Guarded by _sync: 1 while an OnConnected/OnReconnected handler runs; a RaiseClosed in that window stores
        // its close here and the connect path raises OnClosed after the handler returned (#1103).
        private int _connectEventInFlight;
        private bool _hasDeferredClose;
        private WebSocketCloseCode _deferredCloseCode;
        private string _deferredCloseReason;
        private int _nextReconnectAttempt = 1;

        // 1 while a ConnectAsync owns the session reset and initial connect, guarded by _sync (#1100).
        private int _connectInProgress;

        // 1 once the current ConnectAsync connected: a later send on a dropped, replaced or closed connection
        // is a ConnectionClosed outcome, not a usage error (#1113). Reset by ConnectAsync.
        private int _sessionOpened;

        // The last disconnect or close of the current session; its close code and reason go to a send that
        // finds no open connection (#1113). Volatile.
        private WebSocketException _lastDisconnect;

        // Guarded by _sync: completes once the reconnect loop that owns it has exited and raised OnClosed, so
        // ConnectAsync starts a new session only after the old loop can no longer touch it (#1100).
        private TaskCompletionSource<bool> _reconnectLoopDone;

        // Owned by the running reconnect loop (created, published and disposed by it); CloseAsync and Abort
        // only cancel it, so a caller's close stops the backoff delay and the replacement connect (#1105).
        private CancellationTokenSource _reconnectCts;

        // Guarded by _sync: a disconnect of the current connection that arrived while the reconnect loop
        // was active. The loop owner runs the loop again for it instead of releasing the loop (#417).
        private PendingDisconnect _pendingDisconnect;

        // #1108: the metrics and health of the last connection, read by Metrics and Health between connections.
        // One immutable object published with Volatile.Write or Interlocked.CompareExchange: the two structs span
        // many words, and a plain field copy can tear when a child callback writes while another thread reads.
        private LatestSnapshot _latest = LatestSnapshot.CreateInitial();

        // #1554: one relay per subscribed child, so a callback knows which child raised it and every unsubscribe
        // removes the delegates its subscribe added. Guarded by _sync; at most the current child, a child being
        // connected and one being released are listed.
        private readonly List<ChildCallbacks> _childCallbacks = new List<ChildCallbacks>(2);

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
        /// <inheritdoc />
        public event Action<int, TimeSpan> OnReconnecting;
        /// <inheritdoc />
        public event Action OnReconnected;

        /// <summary>Creates a reconnecting client that uses the transport registered with <see cref="WebSocketTransportFactory"/>.</summary>
        public ResilientWebSocketClient()
            : this(null, null)
        {
        }

        /// <summary>Creates a reconnecting client over <paramref name="transport"/>; the caller keeps ownership of the transport.</summary>
        public ResilientWebSocketClient(IWebSocketTransport transport)
            : this(transport ?? throw new ArgumentNullException(nameof(transport)), null)
        {
        }

        /// <summary>
        /// Used by <see cref="WebSocketClient.Create"/>: binds <paramref name="options"/> (already cloned and
        /// validated) for <see cref="ConnectAsync(Uri, CancellationToken)"/>; a null transport means the
        /// registered default factory (#1109).
        /// </summary>
        internal ResilientWebSocketClient(IWebSocketTransport transport, WebSocketConnectionOptions options)
        {
            _providedTransport = transport;
            _boundOptions = options;
            _receiver = new WebSocketReceiveFrontEnd(ThrowIfDisposed, null, RaiseError);
        }

        /// <summary>The receive front end and its delivery queue (tests and diagnostics).</summary>
        internal WebSocketReceiveFrontEnd Receiver => _receiver;

        /// <summary>The current inner connection, or null between connections (tests and diagnostics).</summary>
        internal WebSocketConnection CurrentConnection => (Volatile.Read(ref _client) as WebSocketClient)?.Connection;

        /// <summary>The current child client, or null between connections (tests and diagnostics).</summary>
        internal IWebSocketClient CurrentChild => Volatile.Read(ref _client);

        /// <inheritdoc />
        public WebSocketState State
        {
            get
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return WebSocketState.Closed;

                if (Volatile.Read(ref _reconnectLoopActive) != 0)
                    return WebSocketState.Connecting;

                var client = Volatile.Read(ref _client);
                return client?.State ?? WebSocketState.None;
            }
        }

        /// <inheritdoc />
        public string SubProtocol => Volatile.Read(ref _client)?.SubProtocol;

        /// <inheritdoc />
        public WebSocketMetrics Metrics
        {
            get
            {
                var client = Volatile.Read(ref _client);
                return client?.Metrics ?? Volatile.Read(ref _latest).Metrics;
            }
        }

        /// <inheritdoc />
        public WebSocketHealthSnapshot Health
        {
            get
            {
                var client = Volatile.Read(ref _client);
                return client?.Health ?? Volatile.Read(ref _latest).Health;
            }
        }

        /// <summary>
        /// Connects with the options bound by <see cref="WebSocketClient.Create"/>, or with default options
        /// when the client was constructed directly.
        /// </summary>
        public Task ConnectAsync(Uri uri, CancellationToken ct = default)
        {
            // #1140: WebSocketClient.Create already cloned and validated the bound options, and nothing mutates them.
            return ConnectCoreAsync(uri, _boundOptions, optionsFrozen: _boundOptions != null, ct);
        }

        /// <inheritdoc />
        public Task ConnectAsync(Uri uri, WebSocketConnectionOptions options, CancellationToken ct = default)
        {
            return ConnectCoreAsync(uri, options, optionsFrozen: false, ct);
        }

        private async Task ConnectCoreAsync(
            Uri uri,
            WebSocketConnectionOptions options,
            bool optionsFrozen,
            CancellationToken ct)
        {
            ThrowIfDisposed();

            // #1093: rejected before any state change, event or reconnect attempt.
            WebSocketConnection.ValidateConnectUri(uri);

            // #1140: cloned and validated once, at the public entry point; each attempt derives its own copy below.
            if (!optionsFrozen)
            {
                options = options?.Clone() ?? new WebSocketConnectionOptions();
                options.Validate();
            }

            CancellationTokenSource previousLifecycle;
            Task previousPump;
            Task previousLoop;
            lock (_sync)
            {
                ThrowIfCannotConnectLocked();
                previousLifecycle = _lifecycleCts;
                previousPump = Volatile.Read(ref _receivePumpTask);
                previousLoop = _reconnectLoopDone?.Task;
                _connectInProgress = 1;
            }

            try
            {
                // #1100: the previous session's pump and reconnect loop end before its flags and queue are reset;
                // a late disconnect of the old connection would otherwise read the new session's state, tear the
                // new connection down or complete its queue. The canceled token stops both promptly.
                CancelQuietly(previousLifecycle);
                await ObserveQuietlyAsync(previousPump).ConfigureAwait(false);
                await ObserveQuietlyAsync(previousLoop).ConfigureAwait(false);

                BoundedAsyncQueue<WebSocketMessage> previousQueue;
                lock (_sync)
                {
                    ThrowIfDisposed();
                    if (Volatile.Read(ref _reconnectLoopActive) != 0)
                        throw new InvalidOperationException("ConnectAsync cannot run while a reconnect is in progress.");

                    _uri = uri;
                    _options = options;
                    previousQueue = _receiver.ReplaceQueue(WebSocketMessageQueue.Create(options));
                    Interlocked.CompareExchange(ref _receivePumpTask, null, previousPump);
                    _lifecycleCts?.Dispose();
                    _lifecycleCts = new CancellationTokenSource();
                    _closedEventRaised = 0;
                    _manualClose = 0;
                    _nextReconnectAttempt = 1;
                    Volatile.Write(ref _sessionOpened, 0);
                    Volatile.Write(ref _lastDisconnect, null);
                    Volatile.Write(ref _latest, LatestSnapshot.CreateInitial());
                }

                // A connection that ended on its own leaves its unread messages readable (#1106); they belong to
                // the previous connection, so a new ConnectAsync releases them.
                CompleteAndDrainQueue(previousQueue, null);

                await ConnectReplacementClientAsync(initialConnect: true, ct).ConfigureAwait(false);
            }
            finally
            {
                lock (_sync)
                    _connectInProgress = 0;
            }
        }

        /// <summary>
        /// A usage error while the client is open, connecting, or reconnecting on its own. A loop the caller
        /// already stopped (CloseAsync, Abort) is not refused: ConnectAsync waits for it to exit (#1100).
        /// </summary>
        private void ThrowIfCannotConnectLocked()
        {
            if (_connectInProgress != 0)
                throw new InvalidOperationException("ConnectAsync is already in progress.");

            if (Volatile.Read(ref _reconnectLoopActive) != 0 && !IsClosedByCaller())
            {
                throw new InvalidOperationException(
                    "ConnectAsync cannot run while a reconnect is in progress. Call CloseAsync or Abort first.");
            }

            var client = _client;
            if (client != null && (client.State == WebSocketState.Open || client.State == WebSocketState.Connecting))
            {
                throw new InvalidOperationException(
                    "Client is already connected or connecting. Current state: " + client.State + ".");
            }
        }

        /// <inheritdoc />
        public async Task SendAsync(string message, CancellationToken ct = default)
        {
            ThrowIfDisposed();

            if (message == null)
                throw new ArgumentNullException(nameof(message));

            var client = RequireOpenClient();
            try
            {
                await client.SendAsync(message, ct).ConfigureAwait(false);
            }
            catch (ObjectDisposedException ex)
            {
                throw CreateReplacedClientException(ex);
            }
        }

        /// <inheritdoc />
        async Task IUtf8TextSender.SendUtf8TextAsync(ReadOnlyMemory<byte> utf8Text, CancellationToken ct)
        {
            ThrowIfDisposed();

            var client = RequireOpenClient();
            try
            {
                await Utf8TextSender.SendAsync(client, utf8Text, ct).ConfigureAwait(false);
            }
            catch (ObjectDisposedException ex)
            {
                throw CreateReplacedClientException(ex);
            }
        }

        /// <inheritdoc />
        public async Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            ThrowIfDisposed();

            var client = RequireOpenClient();
            try
            {
                await client.SendAsync(data, ct).ConfigureAwait(false);
            }
            catch (ObjectDisposedException ex)
            {
                throw CreateReplacedClientException(ex);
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
            // Before the first ConnectAsync the front end has no queue and throws InvalidOperationException (#1101).
            return _receiver.ReceiveAsync(ct);
        }

        /// <inheritdoc />
        public IAsyncEnumerable<WebSocketMessage> ReceiveAllAsync(CancellationToken ct = default)
        {
            ThrowIfDisposed();

            var state = State;
            if (state == WebSocketState.None)
            {
                throw new InvalidOperationException(
                    "ReceiveAllAsync requires Open, Connecting, Closing, or Closed state. Current state: " + state + ".");
            }

            return _receiver.ReceiveAll(ct);
        }

        /// <inheritdoc />
        public async Task CloseAsync(
            WebSocketCloseCode code = WebSocketCloseCode.NormalClosure,
            string reason = null,
            CancellationToken ct = default)
        {
            ThrowIfDisposed();

            // #1102: a code the Close frame cannot carry (1005, 1006, 1015, ...) fails before anything changes,
            // so the connection stays attached and open.
            if (!WebSocketConstants.ValidateCloseCode((int)code, allowReservedLocal: false))
            {
                throw new WebSocketException(
                    WebSocketError.InvalidCloseCode,
                    "Close code is not valid for wire transmission.");
            }

            Interlocked.Exchange(ref _manualClose, 1);
            Interlocked.Exchange(ref _nextReconnectAttempt, 1);
            CancelReconnectLoop();

            ExceptionDispatchInfo closeFailure = null;
            var client = TakeClient();
            if (client != null)
            {
                UnsubscribeChild(client);
                try
                {
                    await client.CloseAsync(code, reason, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // #1102: the child taken from _client is owned here. A close that failed (canceled, a reason
                    // the frame cannot carry) aborts it, so no live connection, pump or keep-alive loop is left
                    // without an owner and the pump below ends instead of blocking this or a later close.
                    closeFailure = ExceptionDispatchInfo.Capture(ex);
                    client.Abort();
                }

                await ReleaseChildAsync(client).ConfigureAwait(false);
            }

            await StopReceivePumpAsync().ConfigureAwait(false);

            CompleteAndDrainQueue(null);
            if (closeFailure != null)
            {
                RaiseClosed(WebSocketCloseCode.AbnormalClosure, string.Empty);
                closeFailure.Throw();
            }

            RaiseClosed(code, reason ?? string.Empty);
        }

        /// <inheritdoc />
        public void Abort()
        {
            Interlocked.Exchange(ref _manualClose, 1);
            Interlocked.Exchange(ref _nextReconnectAttempt, 1);
            CancelReconnectLoop();

            var client = TakeClient();
            if (client != null)
            {
                UnsubscribeChild(client);
                client.Abort();
                client.Dispose();
            }

            CompleteAndDrainQueue(null);
            RaiseClosed(WebSocketCloseCode.AbnormalClosure, string.Empty);
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
                return;

            Interlocked.Exchange(ref _manualClose, 1);
            Interlocked.Exchange(ref _nextReconnectAttempt, 1);
            CancelQuietly(ReadLifecycle());

            var client = TakeClient();
            if (client != null)
            {
                UnsubscribeChild(client);
                client.Abort();
                client.Dispose();
            }

            CompleteAndDrainQueue(new ObjectDisposedException(nameof(ResilientWebSocketClient)));
            RaiseClosed(WebSocketCloseCode.AbnormalClosure, string.Empty);
            DisposeLifecycle();
        }

        /// <inheritdoc />
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
                return;

            Interlocked.Exchange(ref _manualClose, 1);
            Interlocked.Exchange(ref _nextReconnectAttempt, 1);
            CancelQuietly(ReadLifecycle());

            var client = TakeClient();
            if (client != null)
            {
                UnsubscribeChild(client);
                try
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                    client.Abort();
                    client.Dispose();
                }
            }

            await StopReceivePumpAsync().ConfigureAwait(false);

            CompleteAndDrainQueue(new ObjectDisposedException(nameof(ResilientWebSocketClient)));
            RaiseClosed(WebSocketCloseCode.AbnormalClosure, string.Empty);
            DisposeLifecycle();
        }

        private async Task ConnectReplacementClientAsync(
            bool initialConnect,
            CancellationToken externalCt,
            bool stopPreviousReceivePump = true)
        {
            // #1103: captured under the lock Dispose clears it under, so a dispose never leaves this method
            // reading a null or disposed source. A session the caller already ended connects nothing.
            CancellationToken lifecycleToken;
            lock (_sync)
            {
                var lifecycle = _lifecycleCts;
                if (lifecycle == null || IsClosedByCaller())
                {
                    if (initialConnect)
                        throw CreateConnectEndedByCallerException();

                    return;
                }

                lifecycleToken = lifecycle.Token;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(externalCt, lifecycleToken);

            if (stopPreviousReceivePump)
                await StopReceivePumpAsync().ConfigureAwait(false);

            // #1099: the inner client has no delivery queue of its own; the pump below reads its connection directly.
            // The attempt's own copy (the inner client rejects an enabled policy), handed over without another
            // clone (#1140). Made before the child subscribes, so nothing between subscribe and the try below
            // can throw and leave the child's relay registered (#1554).
            var connectOptions = _options?.Clone() ?? new WebSocketConnectionOptions();
            connectOptions.ReconnectPolicy = WebSocketReconnectPolicy.None;

            var passThroughClient = WebSocketClient.CreatePassThrough(_providedTransport);
            IWebSocketClient nextClient = passThroughClient;
            SubscribeChild(nextClient);

            try
            {
                await passThroughClient.ConnectWithFrozenOptionsAsync(_uri, connectOptions, linked.Token)
                    .ConfigureAwait(false);
            }
            catch
            {
                UnsubscribeChild(nextClient);
                await nextClient.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            // A caller's close or dispose that landed while the child was connecting wins, on the initial
            // connect as on a reconnect: the child is released instead of published (#1103, #1105). CloseAsync,
            // Abort and Dispose set their flag before TakeClient takes this lock, so either the flag is seen
            // here or the closer takes the published child from _client itself.
            IWebSocketClient previous = null;
            bool published = false;
            lock (_sync)
            {
                if (!IsClosedByCaller() && !lifecycleToken.IsCancellationRequested)
                {
                    previous = Interlocked.Exchange(ref _client, nextClient);
                    published = true;
                }
            }

            if (!published)
            {
                await ReleaseChildAsync(nextClient).ConfigureAwait(false);
                if (initialConnect)
                    throw CreateConnectEndedByCallerException();

                return;
            }

            if (previous != null)
            {
                UnsubscribeChild(previous);
                await previous.DisposeAsync().ConfigureAwait(false);
            }

            Volatile.Write(ref _latest, new LatestSnapshot(nextClient.Metrics, nextClient.Health));
            if (initialConnect)
                Volatile.Write(ref _sessionOpened, 1);

            Volatile.Write(ref _receivePumpTask, RunReceivePumpAsync(nextClient, lifecycleToken));

            // A close that took the published child since raises OnClosed itself; OnConnected and OnReconnected
            // are not raised after OnClosed (#1103). The check and the in-flight mark are one step under _sync, and
            // a RaiseClosed that runs while the handler does defers OnClosed until the handler returned, so a close
            // on another thread can never put OnClosed before a connect event that is still to come.
            bool closedByCaller;
            bool raiseConnectEvent;
            lock (_sync)
            {
                closedByCaller = IsClosedByCaller();
                raiseConnectEvent = !closedByCaller && Volatile.Read(ref _closedEventRaised) == 0;
                if (raiseConnectEvent)
                    _connectEventInFlight = 1;
            }

            if (!raiseConnectEvent)
            {
                if (closedByCaller && initialConnect)
                    throw CreateConnectEndedByCallerException();

                return;
            }

            try
            {
                // #1116: a throwing handler does not turn the completed (re)connect into a failure.
                if (initialConnect)
                    WebSocketCallbacks.Invoke(OnConnected, "[TurboHTTP] A WebSocket OnConnected handler threw.");
                else
                    WebSocketCallbacks.Invoke(OnReconnected, "[TurboHTTP] A WebSocket OnReconnected handler threw.");
            }
            finally
            {
                await EndConnectEventAsync().ConfigureAwait(false);
            }
        }

        // Clears the in-flight connect event and raises the OnClosed a close deferred while it ran (#1103).
        private async Task EndConnectEventAsync()
        {
            bool raiseDeferred;
            WebSocketCloseCode code;
            string reason;
            lock (_sync)
            {
                _connectEventInFlight = 0;
                raiseDeferred = _hasDeferredClose;
                code = _deferredCloseCode;
                reason = _deferredCloseReason;
                _hasDeferredClose = false;
                _deferredCloseReason = null;
            }

            if (raiseDeferred)
            {
                await new ThreadPoolHop(); // #1652: this can still be the ConnectAsync caller's stack.
                InvokeClosed(code, reason);
            }
        }

        private async Task RunReceivePumpAsync(IWebSocketClient client, CancellationToken ct)
        {
            // #1652: messages (or the close) already received would otherwise raise OnMessage and OnClosed on the
            // stack of the ConnectAsync call that starts the pump. Once per connection, not per message.
            await new ThreadPoolHop();

            // The session's queue and options, swapped only by a ConnectAsync that first waits for this pump to end (#1100).
            var terminalError = await _receiver
                .PumpAsync(
                    client.ReceiveAsync,
                    _receiver.Queue,
                    _options.DeliverPooledMessages,
                    ResetReconnectAttempts,
                    ct)
                .ConfigureAwait(false);

            if (terminalError != null && !ct.IsCancellationRequested)
                await HandleUnexpectedDisconnectAsync(client, terminalError, ct).ConfigureAwait(false);
        }

        // A successfully received application message marks the connection as healthy again.
        private void ResetReconnectAttempts()
        {
            Interlocked.Exchange(ref _nextReconnectAttempt, 1);
        }

        private async Task HandleUnexpectedDisconnectAsync(
            IWebSocketClient disconnectedClient,
            WebSocketException terminalError,
            CancellationToken ct)
        {
            var loopDone = TryEnterReconnectLoop(disconnectedClient, terminalError, ct);
            if (loopDone == null)
                return;

            WebSocketException closedBy = null;
            try
            {
                while (true)
                {
                    PendingDisconnect next;
                    bool loopCompleted = false;
                    try
                    {
                        closedBy = await RunReconnectLoopAsync(terminalError, ct).ConfigureAwait(false);
                        loopCompleted = true;
                    }
                    catch (Exception ex)
                    {
                        // #1104: a loop that ends by an unexpected fault ends the session like exhausted retries,
                        // so ReceiveAsync completes and OnClosed is raised instead of the client hanging.
                        closedBy = new WebSocketException(
                            WebSocketError.ConnectionClosed,
                            "The WebSocket reconnect loop failed.",
                            ex,
                            terminalError.CloseCode,
                            terminalError.CloseReason);
                        _receiver.Complete(closedBy);
                    }
                    finally
                    {
                        // No release of disconnectedClient here: whoever takes a child out of _client owns and
                        // disposes it (this loop before it connects a replacement, CloseAsync, Abort, Dispose).
                        // Releasing it here raced a CloseAsync that had just taken it and was still closing it.
                        next = ExitReconnectLoop(handOff: loopCompleted);
                    }

                    if (next == null)
                        break;

                    // The replacement this loop connected dropped before the loop finished; its own pump could
                    // not take the loop, so it is handled here, counting as the next attempt.
                    closedBy = null;
                    disconnectedClient = next.Client;
                    terminalError = next.Error;
                    ct = next.Token;
                }

                // Raised once the loop is released, so an OnClosed handler may call ConnectAsync (#1100).
                if (closedBy != null)
                {
                    RaiseClosed(
                        closedBy.CloseCode ?? WebSocketCloseCode.AbnormalClosure,
                        closedBy.CloseReason ?? string.Empty);
                }
            }
            finally
            {
                loopDone.TrySetResult(true);
            }
        }

        /// <summary>
        /// Takes ownership of the reconnect loop and returns the task source that completes when it exits.
        /// When another disconnect already owns it, a disconnect of the current connection is recorded for that
        /// owner instead of being dropped; a disconnect of a connection the loop already replaced is stale and
        /// ignored. With no loop running, a disconnect of an ended session (canceled token) or of a child that
        /// is no longer the current connection is stale too: it never tears down the current one (#1100).
        /// </summary>
        private TaskCompletionSource<bool> TryEnterReconnectLoop(
            IWebSocketClient client,
            WebSocketException error,
            CancellationToken ct)
        {
            lock (_sync)
            {
                var current = Volatile.Read(ref _client);
                if (_reconnectLoopActive == 0)
                {
                    if (ct.IsCancellationRequested || (current != null && !ReferenceEquals(client, current)))
                        return null;

                    Volatile.Write(ref _reconnectLoopActive, 1);
                    var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _reconnectLoopDone = done;
                    return done;
                }

                if (ReferenceEquals(client, current))
                    _pendingDisconnect = new PendingDisconnect(client, error, ct);

                return null;
            }
        }

        /// <summary>
        /// Releases the reconnect loop, or keeps it and returns the recorded disconnect when that is still
        /// the current connection's and the loop finished normally, so no disconnect is lost between the
        /// replacement's pump starting and the loop ending.
        /// </summary>
        private PendingDisconnect ExitReconnectLoop(bool handOff)
        {
            lock (_sync)
            {
                var pending = _pendingDisconnect;
                _pendingDisconnect = null;

                if (handOff &&
                    pending != null &&
                    !pending.Token.IsCancellationRequested &&
                    ReferenceEquals(pending.Client, Volatile.Read(ref _client)))
                {
                    return pending;
                }

                Volatile.Write(ref _reconnectLoopActive, 0);
                return null;
            }
        }

        /// <summary>
        /// Runs one reconnect loop. Returns the error that ended the session (queue completed; the caller raises
        /// OnClosed after releasing the loop), or null when a replacement connected or a caller's close took over.
        /// </summary>
        private async Task<WebSocketException> RunReconnectLoopAsync(WebSocketException terminalError, CancellationToken ct)
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _manualClose) != 0)
            {
                CompleteAndDrainQueue(terminalError);
                return terminalError;
            }

            Volatile.Write(ref _lastDisconnect, terminalError);
            RaiseError(terminalError);

            WebSocketReconnectPolicy policy = _options?.ReconnectPolicy ?? WebSocketReconnectPolicy.None;
            int attempt = Volatile.Read(ref _nextReconnectAttempt);
            if (attempt < 1)
                attempt = 1;

            using (var reconnectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                // Published before the flags are re-read: CloseAsync and Abort set their flag before they read
                // this field, so a close either cancels this token or is seen by the checks below (#1105).
                Interlocked.Exchange(ref _reconnectCts, reconnectCts);
                var token = reconnectCts.Token;
                try
                {
                    while (!token.IsCancellationRequested && policy.ShouldReconnect(attempt, terminalError.CloseCode))
                    {
                        if (IsClosedByCaller())
                            return null;

                        TimeSpan delay = policy.ComputeDelay(attempt);
                        // #1116: a throwing handler must not end the loop (queue open, no OnClosed).
                        WebSocketCallbacks.Invoke(
                            OnReconnecting,
                            attempt,
                            delay,
                            "[TurboHTTP] A WebSocket OnReconnecting handler threw.");

                        try
                        {
                            await Task.Delay(delay, token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            // CloseAsync, Abort or Dispose: the closer completes the queue and raises OnClosed.
                            return null;
                        }

                        if (IsClosedByCaller())
                            return null;

                        var current = Interlocked.Exchange(ref _client, null);
                        if (current != null)
                        {
                            UnsubscribeChild(current);
                            await current.DisposeAsync().ConfigureAwait(false);
                        }

                        try
                        {
                            await ConnectReplacementClientAsync(
                                initialConnect: false,
                                externalCt: token,
                                stopPreviousReceivePump: false).ConfigureAwait(false);
                            if (!IsClosedByCaller())
                                Interlocked.Exchange(ref _nextReconnectAttempt, attempt + 1);
                            return null;
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            return null;
                        }
                        catch (Exception ex)
                        {
                            terminalError = ex as WebSocketException ??
                                new WebSocketException(WebSocketError.ConnectionClosed, ex.Message, ex);
                            Volatile.Write(ref _lastDisconnect, terminalError);
                            RaiseError(terminalError);
                            attempt++;
                            Interlocked.Exchange(ref _nextReconnectAttempt, attempt);

                            if (IsPermanentConnectFailure(terminalError))
                                break;
                        }
                    }

                    if (token.IsCancellationRequested || IsClosedByCaller())
                        return null;
                }
                finally
                {
                    Interlocked.CompareExchange(ref _reconnectCts, null, reconnectCts);
                }
            }

            // The connection ended on its own: messages already queued stay readable ahead of the
            // ConnectionClosed error (#1106, as WebSocketClient does since #217). Explicit CloseAsync, Abort
            // and Dispose drain whatever is left.
            _receiver.Complete(terminalError);
            return terminalError;
        }

        private async Task ReleaseChildAsync(IWebSocketClient child)
        {
            UnsubscribeChild(child);
            try
            {
                await child.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                child.Abort();
                child.Dispose();
            }
        }

        /// <summary>
        /// A 3xx answer to the opening handshake (redirects are not followed, RFC 6455 section 4.1, #1107), a
        /// 4xx rejection other than 408 Request Timeout and 429 Too Many Requests, a 407 from the proxy
        /// (RFC 9110 section 15.5, #83), a rejected server certificate, an invalid request and a cleartext
        /// policy refusal (#1139) repeat on every attempt: reconnecting would only replay the failure. The
        /// rule lives beside <see cref="WebSocketException.IsRetryable"/>.
        /// </summary>
        internal static bool IsPermanentConnectFailure(WebSocketException error)
        {
            return error != null && error.IsPermanentConnectFailure();
        }

        private Exception CreateReplacedClientException(ObjectDisposedException ex)
        {
            // R5-N2 (#84): a reconnect disposed the child client while this send was using it.
            ThrowIfDisposed();
            return new WebSocketException(
                WebSocketError.ConnectionClosed,
                "The WebSocket connection was closed or replaced during the send.",
                ex);
        }

        /// <summary>
        /// The child to send on. A child that is closing or closed is returned too: its own SendAsync throws
        /// <see cref="WebSocketError.ConnectionClosed"/> with its close status. With no child, a session that
        /// was open (dropped, reconnecting or closed since) fails with ConnectionClosed and the last close
        /// status; only a client that never connected in this session is a usage error (#1113).
        /// </summary>
        private IWebSocketClient RequireOpenClient()
        {
            var client = Volatile.Read(ref _client);
            if (client != null)
            {
                var state = client.State;
                if (state == WebSocketState.Open || state == WebSocketState.Closing || state == WebSocketState.Closed)
                    return client;
            }

            if (Volatile.Read(ref _reconnectLoopActive) != 0 || Volatile.Read(ref _sessionOpened) != 0)
            {
                var last = Volatile.Read(ref _lastDisconnect);
                throw new WebSocketException(
                    WebSocketError.ConnectionClosed,
                    Volatile.Read(ref _reconnectLoopActive) != 0
                        ? "WebSocket connection is closed; a reconnect is in progress."
                        : "WebSocket connection is closed.",
                    null,
                    last?.CloseCode,
                    last?.CloseReason);
            }

            throw new InvalidOperationException(
                "Client must be in Open state to send. Current state: " + State + ".");
        }

        /// <summary>
        /// Takes the current child out of <c>_client</c>; the caller owns it. Under <c>_sync</c>, after the
        /// caller set its close or dispose flag, so a connect publishing a child under the same lock either
        /// sees the flag or hands the child to this caller (#1103).
        /// </summary>
        private IWebSocketClient TakeClient()
        {
            lock (_sync)
                return Interlocked.Exchange(ref _client, null);
        }

        private CancellationTokenSource ReadLifecycle()
        {
            lock (_sync)
                return _lifecycleCts;
        }

        /// <summary>Disposes and clears the lifecycle source under the lock the connect path captures it under (#1103).</summary>
        private void DisposeLifecycle()
        {
            CancellationTokenSource lifecycle;
            lock (_sync)
            {
                lifecycle = _lifecycleCts;
                _lifecycleCts = null;
            }

            lifecycle?.Dispose();
        }

        /// <summary>
        /// A connect that CloseAsync, Abort or Dispose ended: the same outcome as a dispose that cancels the
        /// connect earlier through the lifecycle token (#1103).
        /// </summary>
        private static OperationCanceledException CreateConnectEndedByCallerException()
        {
            return new OperationCanceledException("The WebSocket connect was ended by CloseAsync, Abort or Dispose.");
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
                // Already disposed by Dispose: its pump was canceled then.
            }
        }

        private static async Task ObserveQuietlyAsync(Task task)
        {
            if (task == null)
                return;

            try
            {
                await task.ConfigureAwait(false);
            }
            catch
            {
                // Pump and loop faults are surfaced through OnError/OnClosed.
            }
        }

        private async Task StopReceivePumpAsync()
        {
            var task = Interlocked.Exchange(ref _receivePumpTask, null);
            if (task == null)
                return;

            try
            {
                await task.ConfigureAwait(false);
            }
            catch
            {
                // Pump faults are surfaced through OnError/OnClosed.
            }
        }

        private void CompleteAndDrainQueue(Exception error)
        {
            _receiver.CompleteAndDrain(error);
        }

        private static void CompleteAndDrainQueue(BoundedAsyncQueue<WebSocketMessage> queue, Exception error)
        {
            WebSocketReceiveFrontEnd.CompleteAndDrain(queue, error);
        }

        private bool IsClosedByCaller()
        {
            return Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _manualClose) != 0;
        }

        /// <summary>
        /// Stops a running reconnect loop's backoff delay and replacement connect. Called after the manual-close
        /// flag is set; the loop re-reads the flag after publishing its token, so neither side misses the other.
        /// </summary>
        private void CancelReconnectLoop()
        {
            var cts = Volatile.Read(ref _reconnectCts);
            if (cts == null)
                return;

            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The loop finished this run and disposed its token; it re-reads the flags before reconnecting.
            }
        }

        private void RaiseError(WebSocketException error)
        {
            WebSocketCallbacks.Invoke(OnError, error, "[TurboHTTP] A WebSocket OnError handler threw.");
        }

        /// <summary>
        /// An unattributed metrics callback: publishes without the current-child check. Only the #1108 snapshot
        /// tests call it, to publish between connections from several threads.
        /// </summary>
        internal void HandleChildMetricsUpdated(WebSocketMetrics metrics)
        {
            HandleChildMetricsUpdated(null, metrics);
        }

        /// <summary>
        /// <paramref name="source"/>'s metrics callback; internal so tests can drive a superseded child's late
        /// callback (#1554). The snapshot changes only while <paramref name="source"/> is the current child.
        /// </summary>
        internal void HandleChildMetricsUpdated(IWebSocketClient source, WebSocketMetrics metrics)
        {
            PublishLatest(source, metrics);

            WebSocketCallbacks.Invoke(OnMetricsUpdated, metrics, "[TurboHTTP] A WebSocket OnMetricsUpdated handler threw.");
        }

        /// <summary><paramref name="source"/>'s connection-quality callback (see <see cref="HandleChildMetricsUpdated(IWebSocketClient, WebSocketMetrics)"/>).</summary>
        internal void HandleChildConnectionQualityChanged(IWebSocketClient source, ConnectionQuality quality)
        {
            PublishLatest(source, null);

            WebSocketCallbacks.Invoke(
                OnConnectionQualityChanged,
                quality,
                "[TurboHTTP] A WebSocket OnConnectionQualityChanged handler threw.");
        }

        /// <summary>
        /// Publishes a new <see cref="LatestSnapshot"/> from a child callback (#1108): the metrics passed in (or the
        /// published ones when null) and the current child's health (or the published health between connections).
        /// The compare-exchange loop keeps a concurrent metrics and quality callback from losing each other's part.
        /// </summary>
        /// <remarks>
        /// #1554: a callback from a child that is no longer <c>_client</c> (taken by a close, replaced by a reconnect
        /// or a new ConnectAsync) publishes nothing, so it cannot overwrite the snapshot ConnectAsync reset or the
        /// one a replacement child published. The loop reads <c>_latest</c> before <c>_client</c>: a write of
        /// <c>_latest</c> that follows a swap of <c>_client</c> (ConnectAsync's reset with no child attached, the
        /// replacement's publish) makes the compare-exchange of a check that still saw the old child fail, and the
        /// retry sees the swap. That holds because every write of <c>_latest</c> is a new instance
        /// (<see cref="LatestSnapshot.CreateInitial"/> for resets), so a comparand can never match again after a
        /// later write (no ABA). While a child is attached the getters read it, not the snapshot. A null
        /// <paramref name="source"/> skips the check.
        /// </remarks>
        private void PublishLatest(IWebSocketClient source, WebSocketMetrics? metrics)
        {
            var current = Volatile.Read(ref _latest);
            while (true)
            {
                var client = Volatile.Read(ref _client);
                if (source != null && !ReferenceEquals(client, source))
                    return;

                var next = new LatestSnapshot(metrics ?? current.Metrics, client?.Health ?? current.Health);
                var seen = Interlocked.CompareExchange(ref _latest, next, current);
                if (ReferenceEquals(seen, current))
                    return;

                current = seen;
            }
        }

        /// <summary>Subscribes the resilient client to <paramref name="child"/>'s diagnostics through its own relay (#1554).</summary>
        private void SubscribeChild(IWebSocketClient child)
        {
            var callbacks = new ChildCallbacks(this, child);
            lock (_sync)
                _childCallbacks.Add(callbacks);

            child.OnMetricsUpdated += callbacks.MetricsUpdated;
            child.OnConnectionQualityChanged += callbacks.ConnectionQualityChanged;
        }

        /// <summary>
        /// Removes <paramref name="child"/>'s relay; a second call for the same child does nothing. A callback the
        /// child already dispatched still runs, and <see cref="PublishLatest"/> ignores it once the child is not current.
        /// </summary>
        private void UnsubscribeChild(IWebSocketClient child)
        {
            ChildCallbacks callbacks = null;
            lock (_sync)
            {
                for (int i = 0; i < _childCallbacks.Count; i++)
                {
                    if (ReferenceEquals(_childCallbacks[i].Child, child))
                    {
                        callbacks = _childCallbacks[i];
                        _childCallbacks.RemoveAt(i);
                        break;
                    }
                }
            }

            if (callbacks == null)
                return;

            child.OnMetricsUpdated -= callbacks.MetricsUpdated;
            child.OnConnectionQualityChanged -= callbacks.ConnectionQualityChanged;
        }

        private void RaiseClosed(WebSocketCloseCode code, string reason)
        {
            if (Interlocked.CompareExchange(ref _closedEventRaised, 1, 0) != 0)
                return;

            Volatile.Write(
                ref _lastDisconnect,
                new WebSocketException(WebSocketError.ConnectionClosed, "WebSocket connection is closed.", null, code, reason));

            // An OnConnected/OnReconnected handler is running: its connect path raises OnClosed when it returns (#1103).
            lock (_sync)
            {
                if (_connectEventInFlight != 0)
                {
                    _hasDeferredClose = true;
                    _deferredCloseCode = code;
                    _deferredCloseReason = reason;
                    return;
                }
            }

            InvokeClosed(code, reason);
        }

        private void InvokeClosed(WebSocketCloseCode code, string reason)
        {
            WebSocketCallbacks.Invoke(OnClosed, code, reason ?? string.Empty, "[TurboHTTP] A WebSocket OnClosed handler threw.");
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(ResilientWebSocketClient));
        }

        /// <summary>
        /// The last connection's metrics and health as one immutable object, swapped whole so a reader never
        /// sees a half-written struct (#1108).
        /// </summary>
        private sealed class LatestSnapshot
        {
            /// <summary>
            /// A new empty snapshot. Every write of <c>_latest</c> is a fresh instance (#1554): a shared reset object
            /// would let a stale publish's compare-exchange succeed against a later reset (ABA).
            /// </summary>
            public static LatestSnapshot CreateInitial() => new LatestSnapshot(default, WebSocketHealthSnapshot.Unknown);

            public LatestSnapshot(WebSocketMetrics metrics, WebSocketHealthSnapshot health)
            {
                Metrics = metrics;
                Health = health;
            }

            public WebSocketMetrics Metrics { get; }

            public WebSocketHealthSnapshot Health { get; }
        }

        /// <summary>
        /// One child's diagnostics relay (#1554): its delegates carry the child, so the resilient client can tell a
        /// late callback from a superseded child from one raised by the current child.
        /// </summary>
        private sealed class ChildCallbacks
        {
            private readonly ResilientWebSocketClient _owner;

            public ChildCallbacks(ResilientWebSocketClient owner, IWebSocketClient child)
            {
                _owner = owner;
                Child = child;
                MetricsUpdated = RelayMetricsUpdated;
                ConnectionQualityChanged = RelayConnectionQualityChanged;
            }

            public IWebSocketClient Child { get; }

            public Action<WebSocketMetrics> MetricsUpdated { get; }

            public Action<ConnectionQuality> ConnectionQualityChanged { get; }

            private void RelayMetricsUpdated(WebSocketMetrics metrics)
            {
                _owner.HandleChildMetricsUpdated(Child, metrics);
            }

            private void RelayConnectionQualityChanged(ConnectionQuality quality)
            {
                _owner.HandleChildConnectionQualityChanged(Child, quality);
            }
        }

        private sealed class PendingDisconnect
        {
            public PendingDisconnect(IWebSocketClient client, WebSocketException error, CancellationToken token)
            {
                Client = client;
                Error = error;
                Token = token;
            }

            public IWebSocketClient Client { get; }

            public WebSocketException Error { get; }

            public CancellationToken Token { get; }
        }
    }
}
