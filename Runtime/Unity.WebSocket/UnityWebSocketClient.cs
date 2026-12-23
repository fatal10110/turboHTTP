#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Unity;
using TurboHTTP.WebSocket;
using UnityEngine;
using UnityEngine.Events;

namespace TurboHTTP.Unity.WebSocket
{
    /// <summary>Serializable <see cref="UnityEvent{T0}"/> carrying a string (a text message or an error message).</summary>
    [Serializable]
    public sealed class UnityWebSocketStringEvent : UnityEvent<string>
    {
    }

    /// <summary>Serializable <see cref="UnityEvent{T0}"/> carrying a binary message payload.</summary>
    [Serializable]
    public sealed class UnityWebSocketBytesEvent : UnityEvent<byte[]>
    {
    }

    /// <summary>Serializable <see cref="UnityEvent{T0}"/> carrying a WebSocket close code.</summary>
    [Serializable]
    public sealed class UnityWebSocketIntEvent : UnityEvent<int>
    {
    }

    /// <summary>
    /// MonoBehaviour component for Unity-friendly WebSocket lifecycle handling.
    /// </summary>
    public sealed class UnityWebSocketClient : MonoBehaviour
    {
        private static readonly object ActiveGate = new object();
        private static readonly List<UnityWebSocketClient> ActiveClients = new List<UnityWebSocketClient>();
        private static int _quittingHookRegistered;

        // Sent with GoingAway on every close the component starts (disconnect, pause, disable), so it names none.
        private const string CloseDescription = "Client disconnected.";

        [SerializeField]
        private string _uri;

        [SerializeField]
        private bool _autoConnect;

        [SerializeField]
        private bool _autoReconnect;

        [SerializeField]
        private string _subProtocol;

        [SerializeField]
        private float _pingIntervalSeconds = 25f;

        [SerializeField]
        private bool _disconnectOnPause = true;

        [SerializeField]
        [Tooltip("Allow ws:// and http:// proxy legs on iOS/Android players, where cleartext is refused by default. " +
                 "Android also requires the app's network security config to permit the host.")]
        private bool _allowCleartext;

        /// <summary>Invoked on the main thread when the connection opens.</summary>
        [Header("Events")]
        public UnityEvent OnConnectedEvent = new UnityEvent();
        /// <summary>Invoked on the main thread with the text of each received text message.</summary>
        public UnityWebSocketStringEvent OnMessageReceivedEvent = new UnityWebSocketStringEvent();
        /// <summary>Invoked on the main thread with a copy of each received binary message payload.</summary>
        public UnityWebSocketBytesEvent OnBinaryReceivedEvent = new UnityWebSocketBytesEvent();
        /// <summary>Invoked on the main thread with the close code when the connection closes.</summary>
        public UnityWebSocketIntEvent OnDisconnectedEvent = new UnityWebSocketIntEvent();
        /// <summary>Invoked on the main thread with the error message when the connection reports an error.</summary>
        public UnityWebSocketStringEvent OnErrorEvent = new UnityWebSocketStringEvent();

        /// <summary>
        /// Raised on the main thread when the connection closes, right after <see cref="OnDisconnectedEvent"/> and
        /// exactly as often, with the close description as well as the code. Code only: it is not shown in the
        /// inspector.
        /// </summary>
        public event Action<UnityWebSocketCloseReason> OnClosed;

        // Guards the connection/lifecycle fields below. Unity messages run on the main thread; connect and
        // disconnect continuations run on the thread pool (#91).
        private readonly object _stateGate = new object();
        private Connection _connection;
        private Task _connectTask;
        private int _connectGeneration;
        private CancellationTokenSource _connectAttemptCts;
        private Task _disconnectTask;
        private int _generation;
        private LifecycleCancellationBinding _lifecycleBinding;
        private CancellationTokenSource _componentCts;

        private int _disposed;

        // Main thread only (Unity messages).
        private bool _pauseDisconnected;

        /// <summary>
        /// Test seam: creates the client for each connect. <see langword="null"/> uses
        /// <see cref="WebSocketClient.Create(WebSocketConnectionOptions, IWebSocketTransport)"/>.
        /// </summary>
        internal Func<WebSocketConnectionOptions, IWebSocketClient> ClientFactory { get; set; }

        /// <summary>
        /// Test seam: the serialized URI.
        /// </summary>
        internal string ConfiguredUri
        {
            get => _uri;
            set => _uri = value;
        }

        /// <summary>Whether the current connection is open.</summary>
        public bool IsConnected => Volatile.Read(ref _connection)?.Client.State == WebSocketState.Open;

        /// <summary>State of the current connection, or <see cref="WebSocketState.None"/> when there is none.</summary>
        public WebSocketState ConnectionState => Volatile.Read(ref _connection)?.Client.State ?? WebSocketState.None;

        /// <summary>
        /// Whether the next connect may use cleartext (<c>ws://</c> or an <c>http://</c> proxy leg)
        /// on iOS/Android players, where it is refused by default. <see langword="false"/> keeps the
        /// platform default (<see cref="TurboHTTP.Core.CleartextTrafficPolicy.DefaultAllowCleartext"/>).
        /// On Android the app's network security configuration must also permit the host.
        /// </summary>
        public bool AllowCleartext
        {
            get => _allowCleartext;
            set => _allowCleartext = value;
        }

        /// <summary>
        /// Adjusts the options of each connect, for what the inspector does not offer: request headers
        /// (<see cref="WebSocketConnectionOptions.CustomHeaders"/>), the TLS backend
        /// (<see cref="WebSocketConnectionOptions.TlsBackend"/>), a proxy
        /// (<see cref="WebSocketConnectionOptions.ProxySettings"/>), a reconnect policy, timeouts and limits.
        /// <see langword="null"/> (the default) uses the inspector settings alone.
        /// </summary>
        /// <remarks>
        /// <para>Called once per connect attempt, with new options that already hold the inspector settings, so
        /// what it sets wins. It runs synchronously inside <see cref="ConnectAsync"/>, on the thread that called
        /// it: the main thread for Auto Connect, for the connect after a pause, and for a
        /// <see cref="Connect"/> made there. It is not called when the component is already connected or
        /// connecting. Automatic reconnects (Auto Reconnect) reuse the options of the connect they
        /// follow and do not call it again.</para>
        /// <para>Set it before the connect: Auto Connect connects in <c>OnEnable</c>, so for a component in a
        /// scene turn Auto Connect off and call <see cref="Connect"/> after setting it.</para>
        /// <para>It is never serialized. Keep credentials here, read from where the app stores them at run time,
        /// rather than in a serialized field, which would put them in the scene and in the build. If it throws, the
        /// connect fails with an <see cref="InvalidOperationException"/> whose inner exception is the one thrown;
        /// the error the component logs names only that exception's type, not its message.</para>
        /// </remarks>
        public Action<WebSocketConnectionOptions> ConfigureOptions { get; set; }

        // Internal for tests (#964).
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        internal static void ResetStatics()
        {
            lock (ActiveGate)
            {
                ActiveClients.Clear();
            }

            Interlocked.Exchange(ref _quittingHookRegistered, 0);
        }

        private void OnEnable()
        {
            lock (ActiveGate)
            {
                if (!ActiveClients.Contains(this))
                    ActiveClients.Add(this);
            }

            EnsureQuittingHook();
            EnsureLifecycleScope();

            if (_autoConnect)
                Connect();
        }

        private void OnDisable()
        {
            lock (ActiveGate)
            {
                ActiveClients.Remove(this);
            }

            // Also supersedes a connect still in flight, so a disabled component never ends up connected.
            if (IsConnected || IsConnectInFlight())
                Disconnect();
        }

        private void OnDestroy()
        {
            if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
                return;

            lock (ActiveGate)
            {
                ActiveClients.Remove(this);
            }

            Connection connection;
            CancellationTokenSource componentCts;
            LifecycleCancellationBinding lifecycleBinding;
            CancellationTokenSource connectAttempt;
            lock (_stateGate)
            {
                _generation++;
                connection = _connection;
                Volatile.Write(ref _connection, null);
                componentCts = _componentCts;
                _componentCts = null;
                lifecycleBinding = _lifecycleBinding;
                _lifecycleBinding = null;
                connectAttempt = TakeConnectAttempt_NoLock();
            }

            CancelQuietly(connectAttempt);

            // Cancel first: an in-flight connect or graceful close (OnDisable in the previous frame) stops
            // and aborts its own client. Linked tokens are only created under _stateGate, which now sees
            // no source, so disposing the sources after the cancel cannot race a reader (#177).
            CancelQuietly(componentCts);

            if (connection != null)
            {
                connection.Unwire(this);
                AbortAndDispose(connection);
            }

            lifecycleBinding?.Dispose();
            componentCts?.Dispose();
        }

        // Internal for tests; Unity calls it as a player message regardless of access.
        internal void OnApplicationPause(bool pauseStatus)
        {
            // Keep-alive deadlines that ran across the suspension restart instead of closing live connections
            // with PongTimeout (#1132). WebSocketResumeListener reports it for every connection; this call keeps the
            // signal tied to the component's own pause handling (a second report is harmless).
            if (!pauseStatus)
                WebSocketConnection.NotifyApplicationResumed();

            if (!_disconnectOnPause)
                return;

            if (pauseStatus)
            {
                if (IsConnected || IsConnectInFlight())
                {
                    _pauseDisconnected = true;
                    Disconnect();
                }
            }
            else if (_autoReconnect && _pauseDisconnected)
            {
                _pauseDisconnected = false;
                Connect();
            }
        }

        /// <summary>Starts <see cref="ConnectAsync"/> without awaiting it (for UnityEvent wiring); a failure is logged, not thrown.</summary>
        public void Connect()
        {
            ObserveTask(ConnectAsync(), "connect");
        }

        /// <summary>
        /// Connects to the configured URI. A connect issued while a disconnect is closing the previous
        /// connection waits for that close to finish first, so the new client is never torn down by it
        /// (#91). A <see cref="Disconnect"/> (or destroy) issued while this connect is in flight cancels it.
        /// </summary>
        public Task ConnectAsync(CancellationToken ct = default)
        {
            ThrowIfDisposed();

            var completion = new TaskCompletionSource<bool>();
            Task supersededConnect = null;
            Task pendingDisconnect;
            int generation;
            lock (_stateGate)
            {
                EnsureLifecycleScope_NoLock();

                if (_connectTask != null && !_connectTask.IsCompleted)
                {
                    if (_connectGeneration == _generation)
                        return _connectTask;

                    // A disconnect superseded that connect; it tears down its own client. Start a new one
                    // after it so the two connections' events stay ordered.
                    supersededConnect = _connectTask;
                }
                else if (IsLive(_connection) && (_disconnectTask == null || _disconnectTask.IsCompleted))
                {
                    // Nothing to connect, so ConfigureOptions is not called either.
                    return Task.CompletedTask;
                }

                pendingDisconnect = _disconnectTask;
                generation = _generation;
                _connectTask = completion.Task;
                _connectGeneration = generation;
            }

            // Published first, started outside the lock (synchronously up to its first await).
            CompleteFrom(ConnectCoreAsync(supersededConnect, pendingDisconnect, generation, ct), completion);
            return completion.Task;
        }

        /// <summary>Starts <see cref="DisconnectAsync"/> without awaiting it (for UnityEvent wiring); a failure is logged, not thrown.</summary>
        public void Disconnect()
        {
            ObserveTask(DisconnectAsync(), "disconnect");
        }

        /// <summary>
        /// Closes the current connection with <see cref="WebSocketCloseCode.GoingAway"/> and cancels a
        /// connect still in flight. Concurrent calls share one close. <see cref="OnDisconnectedEvent"/> is
        /// raised exactly once per connection.
        /// </summary>
        public Task DisconnectAsync(CancellationToken ct = default)
        {
            TaskCompletionSource<bool> completion = null;
            Connection connection;
            Task sharedDisconnect = null;
            CancellationTokenSource connectAttempt;
            lock (_stateGate)
            {
                _generation++;
                connectAttempt = TakeConnectAttempt_NoLock();

                connection = _connection;
                if (_disconnectTask != null && !_disconnectTask.IsCompleted)
                {
                    sharedDisconnect = _disconnectTask;
                }
                else if (connection != null)
                {
                    completion = new TaskCompletionSource<bool>();
                    _disconnectTask = completion.Task;
                }
            }

            // Outside the lock: cancellation callbacks of the handshake run synchronously.
            CancelQuietly(connectAttempt);

            if (sharedDisconnect != null)
                return sharedDisconnect;

            if (completion == null)
                return Task.CompletedTask;

            CompleteFrom(DisconnectCoreAsync(connection, ct), completion);
            return completion.Task;
        }

        /// <summary>Starts <see cref="SendAsync(string, CancellationToken)"/> without awaiting it; a failure is logged, not thrown.</summary>
        /// <remarks>
        /// A large message is encoded, compressed (with permessage-deflate negotiated) and masked on the calling thread, so do
        /// not send one from the main thread; call this from a thread-pool thread instead. See
        /// <see cref="IWebSocketClient.SendAsync(string, CancellationToken)"/>.
        /// </remarks>
        public void Send(string message)
        {
            ObserveTask(SendAsync(message), "send text");
        }

        /// <summary>Starts <see cref="SendAsync(byte[], CancellationToken)"/> without awaiting it; a failure is logged, not thrown.</summary>
        /// <remarks>
        /// A large message is compressed (with permessage-deflate negotiated) and masked on the calling thread, so do not send
        /// one from the main thread; call this from a thread-pool thread instead. See
        /// <see cref="IWebSocketClient.SendAsync(byte[], CancellationToken)"/>.
        /// </remarks>
        public void Send(byte[] data)
        {
            ObserveTask(SendAsync(data), "send binary");
        }

        /// <summary>Sends a text message on the current connection. Throws <see cref="InvalidOperationException"/> when not connected.</summary>
        /// <remarks>
        /// A large message is encoded, compressed (with permessage-deflate negotiated) and masked on the calling thread, so do
        /// not send one from the main thread; call this from a thread-pool thread instead. See
        /// <see cref="IWebSocketClient.SendAsync(string, CancellationToken)"/>.
        /// </remarks>
        public async Task SendAsync(string message, CancellationToken ct = default)
        {
            var client = RequireClient();
            using var linked = CreateLinkedToken(ct);
            await client.SendAsync(message, linked.Token).ConfigureAwait(false);
        }

        /// <summary>Sends a binary message on the current connection. Throws <see cref="InvalidOperationException"/> when not connected.</summary>
        /// <remarks>
        /// A large message is compressed (with permessage-deflate negotiated) and masked on the calling thread, so do not send
        /// one from the main thread; call this from a thread-pool thread instead. See
        /// <see cref="IWebSocketClient.SendAsync(byte[], CancellationToken)"/>.
        /// </remarks>
        public async Task SendAsync(byte[] data, CancellationToken ct = default)
        {
            var client = RequireClient();
            using var linked = CreateLinkedToken(ct);
            await client.SendAsync(data, linked.Token).ConfigureAwait(false);
        }

        private IWebSocketClient RequireClient()
        {
            ThrowIfDisposed();
            var connection = Volatile.Read(ref _connection);
            if (connection == null)
                throw new InvalidOperationException("WebSocket client is not connected.");

            return connection.Client;
        }

        private bool IsConnectInFlight()
        {
            lock (_stateGate)
            {
                return _connectTask != null && !_connectTask.IsCompleted;
            }
        }

        private async Task ConnectCoreAsync(
            Task supersededConnect,
            Task pendingDisconnect,
            int generation,
            CancellationToken ct)
        {
            // Before the first await: ConfigureOptions runs on the thread that called ConnectAsync, outside
            // _stateGate. What it throws faults the connect task, but only after the waits: a later connect
            // waits for this task alone, so ending it early would let that one overtake the superseded
            // connection's events.
            WebSocketConnectionOptions options;
            try
            {
                options = BuildConnectionOptions();
            }
            finally
            {
                await AwaitQuietly(supersededConnect).ConfigureAwait(false);
                await AwaitQuietly(pendingDisconnect).ConfigureAwait(false);
            }

            Connection stale = null;
            lock (_stateGate)
            {
                ThrowIfSuperseded_NoLock(generation);

                var current = _connection;
                if (current != null)
                {
                    if (IsLive(current))
                        return;

                    // Closed by the peer or failed: replace it.
                    stale = current;
                    Volatile.Write(ref _connection, null);
                }
            }

            if (stale != null)
                await ReleaseConnectionAsync(stale, AbnormalClose).ConfigureAwait(false);

            if (!Uri.TryCreate(_uri, UriKind.Absolute, out var targetUri))
                throw new InvalidOperationException("WebSocket URI is invalid.");

            // Per-attempt source: Disconnect, quit and destroy cancel the handshake itself, so a superseded
            // connect ends at once instead of running to its timeout (#91).
            CancellationTokenSource attempt;
            lock (_stateGate)
            {
                ThrowIfSuperseded_NoLock(generation);
                attempt = new CancellationTokenSource();
                _connectAttemptCts = attempt;
            }

            Connection connection;
            try
            {
                var factory = ClientFactory;
                var client = factory != null ? factory(options) : WebSocketClient.Create(options);
                connection = new Connection(client, new UnityWebSocketBridge(client), this);

                connection.Wire(this);
                try
                {
                    using var linked = CreateLinkedToken(ct);
                    using var handshake = CancellationTokenSource.CreateLinkedTokenSource(linked.Token, attempt.Token);
                    await connection.Bridge.ConnectAsync(targetUri, options, handshake.Token).ConfigureAwait(false);
                }
                catch
                {
                    connection.Unwire(this);
                    await connection.Bridge.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }
            finally
            {
                lock (_stateGate)
                {
                    if (ReferenceEquals(_connectAttemptCts, attempt))
                        _connectAttemptCts = null;
                }

                // A canceler that took the source before this point gets ObjectDisposedException, which
                // CancelQuietly ignores: the attempt is over either way.
                attempt.Dispose();
            }

            bool published;
            lock (_stateGate)
            {
                published = generation == _generation && _connection == null && Volatile.Read(ref _disposed) == 0;
                if (published)
                    Volatile.Write(ref _connection, connection);
            }

            if (published)
                return;

            // A Disconnect or destroy ran while the handshake was in flight: close the client it never saw.
            await CloseConnectionAsync(connection, CancellationToken.None).ConfigureAwait(false);
            throw new OperationCanceledException("The WebSocket connect was superseded by a disconnect.");
        }

        private static bool IsLive(Connection connection)
        {
            if (connection == null)
                return false;

            var state = connection.Client.State;
            return state == WebSocketState.Open || state == WebSocketState.Connecting;
        }

        private static void CompleteFrom(Task source, TaskCompletionSource<bool> target)
        {
            _ = source.ContinueWith(
                static (t, state) =>
                {
                    var tcs = (TaskCompletionSource<bool>)state;
                    if (t.IsCanceled)
                        tcs.TrySetCanceled();
                    else if (t.IsFaulted)
                        tcs.TrySetException(t.Exception.InnerExceptions);
                    else
                        tcs.TrySetResult(true);
                },
                target,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private static async Task AwaitQuietly(Task task)
        {
            if (task == null)
                return;

            try
            {
                await task.ConfigureAwait(false);
            }
            catch
            {
                // That operation reports its own failure.
            }
        }

        private async Task DisconnectCoreAsync(Connection connection, CancellationToken ct)
        {
            try
            {
                await CloseConnectionAsync(connection, ct).ConfigureAwait(false);
            }
            finally
            {
                lock (_stateGate)
                {
                    // Only the connection this disconnect owns; a newer one is never touched (#91).
                    if (ReferenceEquals(_connection, connection))
                        Volatile.Write(ref _connection, null);
                }
            }
        }

        /// <summary>
        /// Graceful close of one connection, then release. Never throws.
        /// </summary>
        private async Task CloseConnectionAsync(Connection connection, CancellationToken ct)
        {
            var closeReason = new UnityWebSocketCloseReason(WebSocketCloseCode.GoingAway, CloseDescription);
            try
            {
                using var linked = CreateLinkedToken(ct);
                await connection.Client.CloseAsync(
                    closeReason.Code,
                    closeReason.Description,
                    linked.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                closeReason = AbnormalClose;

                // OnDestroy cancels and aborts an in-flight close on purpose; that is not a failure.
                if (Volatile.Read(ref _disposed) == 0)
                    Debug.LogError("[TurboHTTP] WebSocket disconnect failed: " + ex.Message);

                try
                {
                    connection.Client.Abort();
                }
                catch
                {
                    // Best effort teardown.
                }
            }

            await ReleaseConnectionAsync(connection, closeReason).ConfigureAwait(false);
        }

        /// <summary>
        /// Unwires and disposes one connection, then raises its <see cref="OnDisconnectedEvent"/> if the
        /// client's own close event has not (an aborted or failed close raises none).
        /// </summary>
        private async Task ReleaseConnectionAsync(Connection connection, UnityWebSocketCloseReason fallbackReason)
        {
            connection.Unwire(this);

            try
            {
                await connection.Client.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                try
                {
                    connection.Client.Dispose();
                }
                catch
                {
                    // Best effort teardown.
                }
            }

            connection.Bridge.Dispose();

            // Queued behind the close event the client raised before CloseAsync completed, so that one
            // wins when it exists.
            if (!connection.DisconnectRaised)
                UnityWebSocketBridge.DispatchLifecycle(
                    () => RaiseDisconnected(connection, fallbackReason),
                    "OnDisconnected");
        }

        private static UnityWebSocketCloseReason AbnormalClose =>
            new UnityWebSocketCloseReason(WebSocketCloseCode.AbnormalClosure, null);

        private WebSocketConnectionOptions BuildConnectionOptions()
        {
            var options = new WebSocketConnectionOptions
            {
                PingInterval = _pingIntervalSeconds <= 0f
                    ? TimeSpan.Zero
                    : TimeSpan.FromSeconds(_pingIntervalSeconds)
            };

            if (!string.IsNullOrWhiteSpace(_subProtocol))
            {
                options.SubProtocols = new[] { _subProtocol.Trim() };
            }

            if (_autoReconnect)
            {
                options.WithReconnection(WebSocketReconnectPolicy.Default);
            }

            // Unchecked keeps the platform default (CleartextTrafficPolicy.DefaultAllowCleartext).
            if (_allowCleartext)
                options.AllowCleartext = true;

            var configure = ConfigureOptions;
            if (configure != null)
            {
                try
                {
                    configure(options);
                }
                catch (Exception ex)
                {
                    // ObserveTask logs the message of this exception; the callback's own message could quote a
                    // credential it was handling, so only its type is named.
                    throw new InvalidOperationException(
                        nameof(ConfigureOptions) + " threw " + ex.GetType().Name + "; see the inner exception.", ex);
                }
            }

            return options;
        }

        private void HandleConnected()
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            OnConnectedEvent?.Invoke();
        }

        private void HandleMessage(WebSocketMessage message)
        {
            if (message == null)
                return;

            try
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return;

                if (message.IsText)
                {
                    OnMessageReceivedEvent?.Invoke(message.Text ?? string.Empty);
                    return;
                }

                // The message is this handler's own (UnityWebSocketBridge.OnMessage), so its array goes to the listeners.
                OnBinaryReceivedEvent?.Invoke(message.TakeArray());
            }
            finally
            {
                message.Dispose();
            }
        }

        private void HandleError(WebSocketException error)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            OnErrorEvent?.Invoke(error?.Message ?? "WebSocket error.");
        }

        private void RaiseDisconnected(Connection connection, UnityWebSocketCloseReason reason)
        {
            if (!connection.TryMarkDisconnected())
                return;

            if (Volatile.Read(ref _disposed) != 0)
                return;

            try
            {
                OnDisconnectedEvent?.Invoke((int)reason.Code);
            }
            finally
            {
                // A throwing listener stops UnityEvent.Invoke; the dispatcher logs its exception.
                OnClosed?.Invoke(reason);
            }
        }

        private static void AbortAndDispose(Connection connection)
        {
            // Destroy and quit raise no events after this point.
            connection.TryMarkDisconnected();

            try
            {
                connection.Client.Abort();
            }
            catch
            {
                // Best effort teardown.
            }

            try
            {
                connection.Bridge.Dispose();
            }
            catch
            {
                // Best effort teardown.
            }
        }

        private CancellationTokenSource CreateLinkedToken(CancellationToken external)
        {
            lock (_stateGate)
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    EnsureLifecycleScope_NoLock();
                    return CancellationTokenSource.CreateLinkedTokenSource(
                        external,
                        _componentCts.Token,
                        _lifecycleBinding.Token);
                }
            }

            // Destroyed: the component's sources are gone, so hand out an already canceled one.
            var canceled = new CancellationTokenSource();
            canceled.Cancel();
            return canceled;
        }

        private void EnsureLifecycleScope()
        {
            lock (_stateGate)
            {
                EnsureLifecycleScope_NoLock();
            }
        }

        private void EnsureLifecycleScope_NoLock()
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            if (_componentCts == null)
                _componentCts = new CancellationTokenSource();

            if (_lifecycleBinding == null)
            {
                _lifecycleBinding = LifecycleCancellation.Bind(
                    owner: this,
                    externalToken: _componentCts.Token,
                    cancelOnOwnerInactive: false);
            }
        }

        private void ThrowIfSuperseded_NoLock(int generation)
        {
            if (generation != _generation || Volatile.Read(ref _disposed) != 0)
                throw new OperationCanceledException("The WebSocket connect was superseded by a disconnect.");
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
                // The owner disposed it after the operation ended; nothing is left to cancel.
            }
            catch (AggregateException ex)
            {
                Debug.LogException(ex);
            }
        }

        private CancellationTokenSource TakeConnectAttempt_NoLock()
        {
            var attempt = _connectAttemptCts;
            _connectAttemptCts = null;
            return attempt;
        }

        // Internal for tests (#964).
        internal static void EnsureQuittingHook()
        {
            if (Interlocked.CompareExchange(ref _quittingHookRegistered, 1, 0) != 0)
                return;

            // ResetStatics clears the flag, but with Enter Play Mode without a domain reload the
            // previous session's subscription is still on Application.quitting: remove it first so the
            // handler runs once on quit, not once per earlier session (#964, #1329).
            Application.quitting -= HandleApplicationQuitting;
            Application.quitting += HandleApplicationQuitting;
        }

        private static void HandleApplicationQuitting()
        {
            UnityWebSocketClient[] snapshot;
            lock (ActiveGate)
            {
                snapshot = ActiveClients.ToArray();
            }

            for (int i = 0; i < snapshot.Length; i++)
            {
                var client = snapshot[i];
                if (client == null)
                    continue;

                client.AbortForQuit();
            }
        }

        private void AbortForQuit()
        {
            Connection connection;
            CancellationTokenSource connectAttempt;
            lock (_stateGate)
            {
                _generation++;
                connection = _connection;
                Volatile.Write(ref _connection, null);
                connectAttempt = TakeConnectAttempt_NoLock();
            }

            CancelQuietly(connectAttempt);

            if (connection == null)
                return;

            connection.Unwire(this);
            AbortAndDispose(connection);
        }

        private void ObserveTask(Task task, string operationName)
        {
            if (task == null)
                return;

            _ = task.ContinueWith(
                t =>
                {
                    if (t.IsCanceled || t.IsCompletedSuccessfully)
                        return;

                    // Teardown after OnDestroy cancels and aborts on purpose.
                    if (Volatile.Read(ref _disposed) != 0)
                        return;

                    var ex = t.Exception?.GetBaseException() ?? t.Exception;
                    Debug.LogError("[TurboHTTP] UnityWebSocketClient " + operationName + " failed: " + ex?.Message);
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(UnityWebSocketClient));
        }

        /// <summary>
        /// One connect attempt's client and bridge, with the once-only disconnect flag (#91).
        /// </summary>
        private sealed class Connection
        {
            private readonly Action<WebSocketCloseCode, string> _closedHandler;
            private int _disconnectRaised;

            public Connection(IWebSocketClient client, UnityWebSocketBridge bridge, UnityWebSocketClient owner)
            {
                Client = client;
                Bridge = bridge;
                _closedHandler = (code, reason) => owner.RaiseDisconnected(this, new UnityWebSocketCloseReason(code, reason));
            }

            public IWebSocketClient Client { get; }

            public UnityWebSocketBridge Bridge { get; }

            public bool DisconnectRaised => Volatile.Read(ref _disconnectRaised) != 0;

            public bool TryMarkDisconnected()
            {
                return Interlocked.Exchange(ref _disconnectRaised, 1) == 0;
            }

            public void Wire(UnityWebSocketClient owner)
            {
                Bridge.OnConnected += owner.HandleConnected;
                Bridge.OnMessage += owner.HandleMessage;
                Bridge.OnError += owner.HandleError;
                Bridge.OnClosed += _closedHandler;
            }

            public void Unwire(UnityWebSocketClient owner)
            {
                Bridge.OnConnected -= owner.HandleConnected;
                Bridge.OnMessage -= owner.HandleMessage;
                Bridge.OnError -= owner.HandleError;
                Bridge.OnClosed -= _closedHandler;
            }
        }
    }
}
