#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// Stateful WebSocket connection that owns stream I/O, state transitions, and close semantics.
    /// </summary>
    internal sealed partial class WebSocketConnection : IDisposable, IAsyncDisposable
    {
        private static readonly IReadOnlyDictionary<WebSocketState, WebSocketState[]> AllowedTransitions =
            new Dictionary<WebSocketState, WebSocketState[]>
            {
                [WebSocketState.None] = new[] { WebSocketState.Connecting, WebSocketState.Closed },
                [WebSocketState.Connecting] = new[] { WebSocketState.Open, WebSocketState.Closed },
                [WebSocketState.Open] = new[] { WebSocketState.Closing, WebSocketState.Closed },
                [WebSocketState.Closing] = new[] { WebSocketState.Closed },
                [WebSocketState.Closed] = Array.Empty<WebSocketState>()
            };


        // Frame-level lock: serialises every frame written through the shared, non-thread-safe frame writer.
        // Data messages take it per fragment so ping/pong frames can go between fragments (RFC 6455 5.4,
        // #86). Never disposed: a racing holder or waiter must still be able to release or acquire it (#84).
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);

        // Message-level lock, taken before _sendLock: one data message at a time (fragments of two messages
        // must not interleave, RFC 6455 5.4), and the Close frame never splits a message (5.5.1).
        private readonly SemaphoreSlim _messageLock = new SemaphoreSlim(1, 1);
        private readonly TaskCompletionSource<WebSocketCloseStatus> _remoteCloseTcs =
            new TaskCompletionSource<WebSocketCloseStatus>(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _state;
        private int _disposed;
        private int _closeFrameSent;
        private int _finalized;

        // #84: the frame writer, the extensions and the message assembler are used by the send funnel and
        // the receive loop while FinalizeClose can run on any thread (Abort, pong timeout, a failed send).
        // The connection holds one reference until FinalizeClose; each user holds one while it works, and
        // the last release disposes them (TryAcquireResources / ReleaseResources).
        private int _resourceRefCount = 1;
        private int _controlFramesWaiting;

        private Stream _stream;
        private IWebSocketTransport _transport;
        private WebSocketConnectionOptions _options;
        private WebSocketFrameReader _frameReader;
        private WebSocketFrameWriter _frameWriter;
        private MessageAssembler _messageAssembler;
        private BoundedAsyncQueue<WebSocketMessage> _receiveQueue;

        private CancellationTokenSource _lifecycleCts;
        private CancellationTokenSource _keepAliveCts;
        private Task _receiveLoopTask;

        // Set once the receive loop was recorded as abandoned socket I/O (TrackAbandonedReceiveLoop, #375).
        private int _receiveLoopTracked;
        private Task _keepAliveTask;

        // #1126: written by the receive loop and FinalizeClose on any thread and read from user threads, so
        // every access goes through Volatile/Interlocked. The close status is published as one immutable
        // holder (a struct of two fields plus a flag could be read torn). _receivedCloseStatus is the first
        // valid Close frame the peer sent, set once by the receive loop: it is the connection close code
        // (RFC 6455 section 7.1.5, #1127). _closeStatus is the final status FinalizeClose publishes.
        private Exception _terminalError;
        private CloseStatusHolder _closeStatus;
        private CloseStatusHolder _receivedCloseStatus;

        // #1123: completed once a local close (CloseAsync, DisposeAsync) starts. From then on the receive
        // loop no longer waits for room in the receive queue: a data message that does not fit is discarded
        // so the loop reaches the peer's Close. Never reset; continuations run asynchronously.
        private readonly TaskCompletionSource<bool> _localCloseStarted =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Data messages discarded because the receive queue was full after a local close started (#1123).
        // Interlocked owned; diagnostics and tests only.
        private long _closingDiscardedMessages;

        private string _subProtocol;
        private IReadOnlyList<string> _negotiatedExtensions = Array.Empty<string>();
        private IReadOnlyList<IWebSocketExtension> _activeExtensions = Array.Empty<IWebSocketExtension>();
        private byte _allowedRsvMask;

        private Uri _remoteUri;
        private DateTimeOffset _connectedAtUtc;

        private long _lastActivityStopwatchTimestamp;
        private long _lastActivityUtcTicks;
        private long _lastApplicationMessageStopwatchTimestamp;
        private long _lastPongTimestamp;
        // The last keep-alive Ping (counter and send timestamp), published before its write so a Pong that
        // arrives at once is matched (#1130). Written by the keep-alive loop, read by the receive loop; Volatile.
        private KeepAlivePing _lastPing;
        private long _pingCounter;

        // Receive-loop backpressure (#78): 1 while the read loop waits for space in _receiveQueue,
        // plus the Stopwatch timestamp of the last time such a wait ended. Interlocked/Volatile owned.
        private int _receiveParked;
        private long _receiveUnparkedTimestamp;

        // Keep-alive iterations that skipped a ping or forgave a pong timeout because of local backpressure.
        // Interlocked owned; diagnostics and tests only.
        private long _keepAliveBackpressureSkips;

        // Keep-alive liveness (#1131, #1132), Interlocked owned; diagnostics and tests only: pong windows
        // extended because bytes arrived (or the application resumed) during them, and pong timeouts that
        // entered the grace re-check.
        private long _keepAliveLivenessExtensions;
        private long _keepAlivePongGraceWaits;

        // Stopwatch timestamp of the last application resume the platform layer reported (#1132). Process
        // wide: a suspension freezes every connection. Interlocked written and read (64-bit, 32-bit IL2CPP).
        private static long s_applicationResumedTimestamp;
        private TaskCompletionSource<long> _pongWaiter;

        // Null when WebSocketConnectionOptions.EnableMetrics is off (#1136); assigned once, before the loops start.
        private WebSocketMetricsCollector _metrics;

        // Interface typed: the implementation is reached only through the options' opt-in, see
        // WebSocketConnectionOptions.EnableHealthMonitoring (#1136).
        private IWebSocketHealthMonitor _healthMonitor;

        // #1480: raises MetricsUpdated and ConnectionQualityChanged off the receive loop, the keep-alive loop and
        // senders. Created with the connection, stopped by FinalizeClose; owns its own lock and worker.
        private readonly WebSocketDiagnosticsDispatcher _diagnostics;

        /// <summary>Creates a connection in the <see cref="WebSocketState.None"/> state.</summary>
        public WebSocketConnection()
        {
            _diagnostics = new WebSocketDiagnosticsDispatcher(RaiseMetricsUpdated, RaiseConnectionQualityChanged);
        }

        public event Action<WebSocketConnection, WebSocketState> StateChanged;

        public event Action<WebSocketConnection, Exception> Error;

        /// <summary>
        /// Raised with a metrics snapshot once the configured message count or time interval is reached.
        /// </summary>
        /// <remarks>
        /// Raised on a dispatcher worker, never on the receive loop, the keep-alive loop or the sending thread, so a
        /// slow handler delays no frame read, Pong reply or send (#1480). One handler runs at a time; while it runs,
        /// newer snapshots replace older pending ones (handlers see snapshots in the order they were taken, possibly
        /// with some skipped). Nothing posted after close, and nothing still pending at close, is raised; a snapshot
        /// the worker had already taken when the connection closed may still be raised once.
        /// </remarks>
        public event Action<WebSocketConnection, WebSocketMetrics> MetricsUpdated;

        /// <summary>Raised when the health monitor's connection quality changes.</summary>
        /// <remarks>
        /// Raised on the same dispatcher worker as <see cref="MetricsUpdated"/>, one handler at a time; a change that
        /// is superseded while a handler runs is coalesced into the newest quality. Nothing posted after close, and
        /// nothing still pending at close, is raised; a quality the worker had already taken when the connection
        /// closed may still be raised once.
        /// </remarks>
        public event Action<WebSocketConnection, ConnectionQuality> ConnectionQualityChanged;

        public WebSocketState State => (WebSocketState)Volatile.Read(ref _state);

        public Uri RemoteUri => _remoteUri;

        public string SubProtocol => _subProtocol;

        public IReadOnlyList<string> NegotiatedExtensions => _negotiatedExtensions;

        public DateTimeOffset ConnectedAtUtc => _connectedAtUtc;

        public DateTimeOffset LastActivityUtc
        {
            get
            {
                long ticks = Volatile.Read(ref _lastActivityUtcTicks);
                return ticks > 0
                    ? new DateTimeOffset(ticks, TimeSpan.Zero)
                    : default;
            }
        }

        public Exception TerminalError => Volatile.Read(ref _terminalError);

        /// <summary>
        /// Number of keep-alive iterations that skipped a ping or forgave a pong timeout because the read
        /// loop was parked on the full receive queue (#78).
        /// </summary>
        internal long KeepAliveBackpressureSkips => Interlocked.Read(ref _keepAliveBackpressureSkips);

        /// <summary>Pong windows the keep-alive extended because the peer sent bytes or the app resumed (#1131).</summary>
        internal long KeepAliveLivenessExtensions => Interlocked.Read(ref _keepAliveLivenessExtensions);

        /// <summary>Pong timeouts that entered the grace re-check before declaring the peer dead (#1132).</summary>
        internal long KeepAlivePongGraceWaits => Interlocked.Read(ref _keepAlivePongGraceWaits);

        /// <summary>
        /// Tests only: replaces the keep-alive grace period (default: the smaller of PongTimeout and
        /// <see cref="WebSocketConstants.KeepAliveTimeoutGracePeriod"/>). Set before connecting.
        /// </summary>
        internal TimeSpan? KeepAliveGracePeriodOverride { get; set; }

        /// <summary>
        /// Tests only (#1271): awaited by the receive loop right after a message entered the delivery queue,
        /// when <see cref="ReceiveAsync"/> can already return it. Set before connecting; null otherwise.
        /// </summary>
        internal Func<Task> MessageEnqueuedTestHook { get; set; }

        /// <summary>Tests only (#1480): the diagnostics dispatcher's current or last worker.</summary>
        internal Task DiagnosticsWorkerTask => _diagnostics.WorkerTask;

        // Tests only (#1136, #1156): the collector, null when metrics are off, and the lock publishing takes.
        internal WebSocketMetricsCollector MetricsCollector => _metrics;
        internal object DiagnosticsSyncRoot => _diagnostics.SyncRoot;

        /// <summary>
        /// Reports that the application resumed from a suspension (iOS/Android backgrounding, #1132). A keep-alive
        /// deadline that was running during the suspension restarts instead of closing a live connection with
        /// PongTimeout: timers that expired while the process was frozen can fire before the read completion
        /// carrying the Pong. Called by the Unity layer on OnApplicationPause(false) (an always-on hidden listener in
        /// TurboHTTP.Unity.WebSocket, so plain WebSocketClient users get it too); safe from any thread.
        /// </summary>
        internal static void NotifyApplicationResumed()
        {
            Interlocked.Exchange(ref s_applicationResumedTimestamp, System.Diagnostics.Stopwatch.GetTimestamp());
        }

        /// <summary>Stopwatch timestamp of the last <see cref="NotifyApplicationResumed"/> (zero if none).</summary>
        internal static long ApplicationResumedTimestamp => Interlocked.Read(ref s_applicationResumedTimestamp);

        // Diagnostics and tests only (#80): receive-loop parking and the delivery queue's byte budget.
        internal bool IsReceiveLoopParked => Volatile.Read(ref _receiveParked) != 0;

        internal int ReceiveQueueCount => _receiveQueue?.Count ?? 0;

        internal long ReceiveQueueBytes => _receiveQueue?.QueuedBytes ?? 0;

        public WebSocketCloseStatus? CloseStatus => ReadCloseStatus();

        /// <summary>Data messages dropped on a full receive queue after a local close started (#1123).</summary>
        internal long ClosingDiscardedMessages => Interlocked.Read(ref _closingDiscardedMessages);

        /// <summary>True while a keep-alive/idle timer source is published and not yet released (#1138).</summary>
        internal bool KeepAliveSourceHeld => Volatile.Read(ref _keepAliveCts) != null;

        /// <summary>
        /// The final close status once FinalizeClose ran, else the status of the peer's Close frame if one was
        /// received, else null. Each holder is published whole, so code and reason always belong together (#1126).
        /// </summary>
        private WebSocketCloseStatus? ReadCloseStatus()
        {
            var holder = Volatile.Read(ref _closeStatus) ?? Volatile.Read(ref _receivedCloseStatus);
            return holder?.Value;
        }

        /// <summary>
        /// Throws <see cref="ArgumentException"/> unless <paramref name="uri"/> is an absolute ws or wss URI
        /// (RFC 6455 section 3). The public connect entry points call it before any state change or event
        /// (#1093); the transport and the handshake keep their own checks.
        /// </summary>
        internal static void ValidateConnectUri(Uri uri)
        {
            if (uri == null)
                throw new ArgumentNullException(nameof(uri));

            if (!uri.IsAbsoluteUri)
                throw new ArgumentException("WebSocket URI must be absolute.", nameof(uri));

            if (!string.Equals(uri.Scheme, "ws", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("WebSocket URI scheme must be 'ws' or 'wss'.", nameof(uri));
            }
        }

        private sealed class CloseStatusHolder
        {
            public CloseStatusHolder(WebSocketCloseStatus value)
            {
                Value = value;
            }

            public WebSocketCloseStatus Value { get; }
        }

        /// <summary>
        /// Maps a connect failure that is neither a handshake rejection, an abort nor the handshake timer
        /// by its cause (#1139), as the HTTP transport does: a TLS authentication failure is a
        /// certificate error, a <see cref="UHttpErrorType.TlsError"/> a failed handshake (not retryable,
        /// #1351), a connect timeout a timeout, an argument the transport rejects (for example
        /// a non-ws scheme) an invalid request, a resolver failure a DNS failure; a
        /// <see cref="WebSocketException"/> keeps its error, and anything else is a dropped connection.
        /// </summary>
        internal static WebSocketException MapConnectFailure(Exception ex)
        {
            switch (ex)
            {
                case WebSocketException wsEx:
                    return wsEx;
                case AuthenticationException _:
                    return new WebSocketException(WebSocketError.CertificateError, ex.Message, ex);
                case TimeoutException _:
                    return new WebSocketException(WebSocketError.Timeout, ex.Message, ex);
                case SocketException socket when IsResolverFailure(SocketErrorNormalizer.Normalize(socket)):
                    return new WebSocketException(WebSocketError.DnsResolutionFailed, ex.Message, ex);
                case ArgumentException _:
                    return new WebSocketException(WebSocketError.InvalidRequest, ex.Message, ex);
                case UHttpException http when http.HttpError?.Type == UHttpErrorType.CertificateError:
                    return new WebSocketException(WebSocketError.CertificateError, ex.Message, ex);
                case UHttpException http when http.HttpError?.Type == UHttpErrorType.TlsError:
                    return new WebSocketException(WebSocketError.HandshakeFailed, ex.Message, ex);
                case UHttpException http when http.HttpError?.Type == UHttpErrorType.Timeout:
                    return new WebSocketException(WebSocketError.Timeout, ex.Message, ex);
                default:
                    return new WebSocketException(WebSocketError.ConnectionClosed, ex.Message, ex);
            }
        }

        // Resolver failures as reported: the normalizer keeps these defined values and maps no raw errno to
        // them (getaddrinfo EAI_* codes are not errno values, see SocketErrorNormalizer, #1290).
        private static bool IsResolverFailure(SocketError error) =>
            error == SocketError.HostNotFound || error == SocketError.NoData || error == SocketError.TryAgain;

        /// <summary>
        /// Current counters; <c>default</c> (every counter and duration zero) before the connection opened and when
        /// <see cref="WebSocketConnectionOptions.EnableMetrics"/> is off.
        /// </summary>
        public WebSocketMetrics Metrics => _metrics?.GetSnapshot() ?? default;

        public WebSocketHealthSnapshot Health =>
            Volatile.Read(ref _healthMonitor)?.GetSnapshot() ?? WebSocketHealthSnapshot.Unknown;

        public async Task ConnectAsync(
            Uri uri,
            IWebSocketTransport transport,
            WebSocketConnectionOptions options,
            CancellationToken ct)
        {
            ThrowIfDisposed();

            // #1093: a non-absolute or non-ws/wss URI is a caller error, rejected before the Connecting transition.
            ValidateConnectUri(uri);
            if (transport == null)
                throw new ArgumentNullException(nameof(transport));

            if (!TryTransitionState(WebSocketState.None, WebSocketState.Connecting))
            {
                throw new InvalidOperationException(
                    "ConnectAsync requires the connection to be in None state. Current state: " + State + ".");
            }

            // #1140: the options are a private copy the caller made once at its public entry point
            // (WebSocketClient, ResilientWebSocketClient: the connection is internal), so they are not cloned
            // again here; they are still validated for direct callers (tests).
            options = options ?? new WebSocketConnectionOptions();
            options.Validate();

            _transport = transport;
            _options = options;
            // FragmentationThreshold applies in WriteMessageFramesAsync; the writer's own threshold serves its test helpers.
            _frameWriter = new WebSocketFrameWriter();
            _messageAssembler = new MessageAssembler(options.MaxMessageSize, options.MaxFragmentCount);
            _receiveQueue = WebSocketMessageQueue.Create(options);
            // #1135: Abort or Dispose during the connect cancels the transport connect and the handshake
            // through this token. Published before the finalized flag is read: an abort that already ran
            // found no source to cancel, so it is canceled here; otherwise the abort cancels it.
            var lifecycleCts = new CancellationTokenSource();
            var lifecycleToken = lifecycleCts.Token;
            Interlocked.Exchange(ref _lifecycleCts, lifecycleCts);
            if (Volatile.Read(ref _finalized) != 0)
                CancelAndDisposeAfterTaskCompletion(ref _lifecycleCts, null);

            List<IWebSocketExtension> configuredExtensions = null;
            var handshakeToken = CancellationToken.None;
            var disposeOnCancel = default(CancellationTokenRegistration);
            try
            {
                // #309: a host without a wire form (Host header, CONNECT authority) fails the
                // handshake before any transport, built-in or custom, opens a socket. The message
                // does not contain the host.
                if (!WireHost.TryFromUri(uri, out var wireHost, out var hostError))
                    throw new WebSocketException(WebSocketError.HandshakeFailed, hostError);

                // #1140: the cleartext policy (#85) holds for every transport, built-in or custom: a ws://
                // target or an http:// proxy leg the options or the platform refuse fails here, before
                // the transport is called (CleartextNotPermitted, not retryable).
                WebSocketCleartextGuard.ThrowIfNotPermitted(uri, wireHost, options);

                using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct, lifecycleToken);
                handshakeCts.CancelAfter(options.HandshakeTimeout);

                handshakeToken = handshakeCts.Token;

                _stream = await transport.ConnectAsync(uri, options, handshakeToken).ConfigureAwait(false);

                // #1135: a transport that ignored the token returns its stream after an abort; the
                // catch below disposes it (FinalizeClose already ran without it).
                lifecycleToken.ThrowIfCancellationRequested();

                // #226: Mono/IL2CPP NetworkStream ignores the token once a read is pending, so a server
                // that accepts and never sends the 101 would hold this call past HandshakeTimeout.
                // Disposing the stream on cancellation faults the pending read or write; the fault is
                // reported as cancellation (or the handshake timeout) below. A token that already fired
                // disposes the stream immediately.
                disposeOnCancel = RegisterDisposeOnCancel(_stream, handshakeToken);

                configuredExtensions = CreateConnectionExtensions(options);

                // Built even without configured extensions: a server that selects any extension the
                // client did not offer must fail the connection (RFC 6455 section 4.1, #81).
                var extensionNegotiator = new WebSocketExtensionNegotiator(configuredExtensions);

                var requestedExtensions = BuildRequestedExtensions(extensionNegotiator);

                var handshakeRequest = WebSocketHandshake.BuildRequest(
                    uri,
                    options.SubProtocols,
                    requestedExtensions,
                    options.CustomHeaders);

                await WebSocketHandshake.WriteRequestAsync(_stream, handshakeRequest, handshakeToken)
                    .ConfigureAwait(false);

                var handshakeResult = await WebSocketHandshakeValidator.ValidateAsync(
                    _stream,
                    handshakeRequest,
                    handshakeToken,
                    options.MaxHandshakeHeaderBytes).ConfigureAwait(false);

                if (!handshakeResult.Success)
                    throw new WebSocketHandshakeException(handshakeResult);

                string serverExtensionsHeader = JoinHeaderValues(
                    handshakeResult.ResponseHeaders.GetValues("Sec-WebSocket-Extensions"));

                var extensionNegotiationResult = extensionNegotiator.ProcessNegotiation(serverExtensionsHeader);

                // An unoffered, duplicate or unhonourable extension in the response always fails the
                // connection, whether or not extensions are required (RFC 6455 sections 4.1 and 9.1).
                if (!extensionNegotiationResult.IsSuccess)
                {
                    string message = "Server extension response rejected: " + extensionNegotiationResult.ErrorMessage;

                    await TrySendExtensionFailureCloseAsync(
                        WebSocketCloseCode.ProtocolError,
                        message,
                        handshakeToken).ConfigureAwait(false);

                    throw CreateExtensionNegotiationException(WebSocketCloseCode.ProtocolError, message);
                }

                if (options.RequireNegotiatedExtensions &&
                    extensionNegotiationResult.ActiveExtensions.Count == 0)
                {
                    const string message =
                        "Server did not negotiate any required WebSocket extension.";

                    await TrySendExtensionFailureCloseAsync(
                        WebSocketCloseCode.MandatoryExtension,
                        message,
                        handshakeToken).ConfigureAwait(false);
                    throw CreateExtensionNegotiationException(WebSocketCloseCode.MandatoryExtension, message);
                }

                // The opening handshake is complete: the stream is now owned by the receive loop and
                // FinalizeClose. A token that fired before the registration was removed may have
                // disposed it, so the connection never opens on it.
                disposeOnCancel.Dispose();
                handshakeToken.ThrowIfCancellationRequested();

                _remoteUri = uri;
                _subProtocol = handshakeResult.NegotiatedSubProtocol;
                _activeExtensions = extensionNegotiationResult.ActiveExtensions;
                _negotiatedExtensions = BuildNegotiatedExtensionNames(_activeExtensions);
                DisposeUnselectedExtensions(configuredExtensions, _activeExtensions);
                configuredExtensions = null;
                _allowedRsvMask = extensionNegotiationResult.AllowedRsvMask;
                if (options.EnableMetrics)
                    _metrics = new WebSocketMetricsCollector();

                var healthMonitor = options.CreateHealthMonitor();
                if (healthMonitor != null)
                {
                    healthMonitor.OnQualityChanged += HandleHealthQualityChanged;
                    Volatile.Write(ref _healthMonitor, healthMonitor);
                }
                _connectedAtUtc = DateTimeOffset.UtcNow;
                _frameReader = new WebSocketFrameReader(
                    options.EffectiveMaxFrameSize,
                    _allowedRsvMask,
                    maxMessageSize: options.MaxMessageSize);

                if (handshakeResult.PrefetchedBytes.Length > 0)
                {
                    _stream = new PrefetchedStream(_stream, handshakeResult.PrefetchedBytes);
                }

                TouchActivity(applicationMessage: false);
                Interlocked.Exchange(ref _lastPongTimestamp, System.Diagnostics.Stopwatch.GetTimestamp());

                if (!TryTransitionState(WebSocketState.Connecting, WebSocketState.Open))
                {
                    throw new InvalidOperationException(
                        "Failed to transition connection from Connecting to Open. Current state: " + State + ".");
                }

                // An abort that won the race right after the transition already finalized the connection
                // (and disposed the stream): report it instead of starting the loops on it (#1135).
                lifecycleToken.ThrowIfCancellationRequested();

                // The captured token: an abort from here on clears _lifecycleCts. The loop runs on the pool
                // (#1652) and can reach its end (a Close frame and EOF right behind the 101) before the rest of
                // this method does, so the connection may already be finalized below.
                Volatile.Write(ref _receiveLoopTask, ReceiveLoopAsync(lifecycleToken));

                // The idle timer runs on its own, so IdleTimeout holds with PingInterval zero (#1137). Both
                // timer loops share _keepAliveCts; FinalizeClose cancels it and disposes it once both ended.
                bool keepAlive = _options.PingInterval > TimeSpan.Zero;
                bool idleTimeout = _options.IdleTimeout > TimeSpan.Zero;
                // #1138: no timers for a connection the loop already finalized. Otherwise the source is built and
                // used through a local (FinalizeClose may clear the field at any time), the task is published
                // before the source, and finalization is re-checked after publishing: a close that ran in
                // between (FinalizeClose found no source) leaves no undisposed source behind.
                if ((keepAlive || idleTimeout) && Volatile.Read(ref _finalized) == 0)
                {
                    var keepAliveCts = CancellationTokenSource.CreateLinkedTokenSource(lifecycleToken);
                    var timerToken = keepAliveCts.Token;
                    var keepAliveTask = keepAlive ? RunKeepAliveLoopAsync(timerToken) : null;
                    var idleTask = idleTimeout ? RunIdleTimeoutLoopAsync(timerToken) : null;
                    var timersTask = keepAliveTask == null ? idleTask
                        : idleTask == null ? keepAliveTask
                        : Task.WhenAll(keepAliveTask, idleTask);
                    Volatile.Write(ref _keepAliveTask, timersTask);
                    Interlocked.Exchange(ref _keepAliveCts, keepAliveCts);
                    if (Volatile.Read(ref _finalized) != 0)
                        CancelAndDisposeAfterTaskCompletion(ref _keepAliveCts, timersTask);
                }
            }
            catch (Exception ex) when (ct.IsCancellationRequested &&
                                       (ex is OperationCanceledException || handshakeToken.IsCancellationRequested))
            {
                // The caller canceled; a disposed-stream fault caused by that cancellation is the
                // same outcome (#226).
                disposeOnCancel.Dispose();
                DisposeExtensions(configuredExtensions);
                await new ThreadPoolHop(); // #1648, as in the catch below.
                FinalizeClose(
                    new WebSocketCloseStatus(WebSocketCloseCode.AbnormalClosure),
                    new WebSocketException(WebSocketError.ConnectionClosed, "WebSocket connect was canceled."));
                DisposeLateStream();
                await ObserveReceiveLoopTerminationAsync().ConfigureAwait(false);
                if (ex is OperationCanceledException)
                    throw;

                throw new OperationCanceledException("WebSocket connect was canceled.", ex, ct);
            }
            catch (Exception ex)
            {
                disposeOnCancel.Dispose();
                DisposeExtensions(configuredExtensions);
                WebSocketException mapped;
                if (ex is WebSocketHandshakeException handshakeEx)
                {
                    // The server answered: its status is the outcome even if the timer fired while the
                    // error body was read (#83).
                    int statusCode = handshakeEx.Result?.StatusCode ?? 0;
                    mapped = new WebSocketException(
                        WebSocketError.HandshakeFailed,
                        ex.Message,
                        ex,
                        statusCode > 0 ? statusCode : (int?)null);
                }
                else if (lifecycleToken.IsCancellationRequested)
                {
                    // #1135: Abort or Dispose ended the connect (not the caller token, not the timer).
                    mapped = new WebSocketException(
                        WebSocketError.ConnectionClosed,
                        "WebSocket connection aborted.",
                        ex);
                }
                else if (handshakeToken.IsCancellationRequested)
                {
                    // HandshakeTimeout expired (the caller token did not fire): the connect phase,
                    // CONNECT tunnel, TLS or the upgrade exchange did not finish in time.
                    mapped = new WebSocketException(
                        WebSocketError.Timeout,
                        "WebSocket opening handshake timed out after " +
                        options.HandshakeTimeout.TotalMilliseconds + " ms.",
                        ex);
                }
                else
                {
                    mapped = MapConnectFailure(ex);
                }

                var closeStatus = mapped.CloseCode.HasValue
                    ? new WebSocketCloseStatus(mapped.CloseCode.Value, mapped.CloseReason ?? string.Empty)
                    : new WebSocketCloseStatus(WebSocketCloseCode.AbnormalClosure);

                // #1648: nothing above has to suspend (a refused cleartext target, a transport that fails at once),
                // and FinalizeClose raises Error and StateChanged(Closed), hence the client's OnError and OnClosed.
                // Raised on the caller's stack, a handler that connects again would nest one attempt in the other
                // until the stack overflows.
                await new ThreadPoolHop();
                FinalizeClose(
                    closeStatus,
                    mapped);
                DisposeLateStream();
                await ObserveReceiveLoopTerminationAsync().ConfigureAwait(false);
                throw mapped;
            }
        }

        /// <summary>
        /// Disposes a stream the transport handed over after an abort had already finalized the
        /// connection without it (#1135). A no-op when <see cref="FinalizeClose"/> took the stream.
        /// </summary>
        private void DisposeLateStream()
        {
            SafeDispose(Interlocked.Exchange(ref _stream, null));
        }

        private static CancellationTokenRegistration RegisterDisposeOnCancel(Stream stream, CancellationToken ct)
        {
            if (stream == null || !ct.CanBeCanceled)
                return default;

            return ct.Register(static state => SafeDispose((Stream)state), stream);
        }

        private async Task TrySendExtensionFailureCloseAsync(
            WebSocketCloseCode closeCode,
            string reason,
            CancellationToken ct)
        {
            var stream = _stream;
            var frameWriter = _frameWriter;
            if (stream == null || frameWriter == null)
                return;

            try
            {
                await frameWriter.WriteCloseAsync(
                    stream,
                    closeCode,
                    reason ?? string.Empty,
                    ct).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort close signaling during failed extension negotiation.
            }
        }

        private static WebSocketException CreateExtensionNegotiationException(
            WebSocketCloseCode closeCode,
            string message)
        {
            var effectiveMessage = string.IsNullOrWhiteSpace(message)
                ? "WebSocket extension negotiation failed."
                : message;

            return new WebSocketException(
                WebSocketError.ExtensionNegotiationFailed,
                effectiveMessage,
                closeCode: closeCode,
                closeReason: effectiveMessage);
        }

        /// <summary>One keep-alive Ping: the counter it carries and its Stopwatch send timestamp (#1130).</summary>
        private sealed class KeepAlivePing
        {
            public KeepAlivePing(long counter, long timestamp)
            {
                Counter = counter;
                Timestamp = timestamp;
            }

            public long Counter { get; }

            public long Timestamp { get; }
        }
    }
}
