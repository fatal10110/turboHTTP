#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Transport.Http2
{
    /// <summary>
    /// Manages a single HTTP/2 connection: initialization, request sending with HPACK headers + DATA,
    /// background frame reading/dispatch, flow control, stream multiplexing, and shutdown.
    /// RFC 9113 Sections 3.4, 4, 5, 6, 8.
    /// </summary>
    internal partial class Http2Connection :
        IDisposable,
        Http2ReceiveWindow.IHost,
        Http2AdmissionQueue.IHost,
        Http2LivenessProbe.IHost
    {
        private const int RecentlyResetStreamSoftLimit = 512;
        private const int RecentlyResetStreamHardLimit = 1024;
        private static readonly TimeSpan DefaultMaintenanceInterval = TimeSpan.FromSeconds(5);
        private static readonly Action<object> s_requestCancellationCallback = static state =>
        {
            ((Http2Stream)state).HandleRequestCancellation();
        };

        // I/O
        private readonly Stream _stream;
        private readonly Http2FrameCodec _codec;

        // HPACK (separate encoder/decoder, each with own dynamic table)
        private readonly HpackEncoder _hpackEncoder;
        private readonly HpackDecoder _hpackDecoder;
        // Reused across requests to avoid per-request List<> allocation.
        // Accessed only inside _writeLock — safe because HTTP/2 HEADERS frames are
        // encoded and sent serially (one HEADERS block at a time per connection).
        private readonly List<(string Name, string Value)> _headerListScratch =
            new List<(string Name, string Value)>(24);
        // Reused across responses to avoid per-response List<> allocation.
        // Accessed only from the single background ReadLoopAsync task — never shared
        // with send paths, so no lock is needed.
        private readonly List<(string Name, string Value)> _decodedHeaderScratch =
            new List<(string Name, string Value)>(24);
        // Current client transport negotiates HTTP/2 only over TLS, so :scheme is always https.
        // If h2c is introduced, this should be promoted to a transport-provided connection property.
        private readonly string _schemeHeader;

        // Stream management
        private readonly Http2ActiveStreams _activeStreams;

        /// <summary>The streamed bodies that ended, completely or with a failure, before they were read (#406).</summary>
        internal Http2EndedBodies EndedBodies { get; } = new Http2EndedBodies();

        // Entries in _activeStreams (OpenStreamCount), Interlocked: raised before a stream is added and lowered
        // after it was removed, by the caller that removed it, so it is never below the table's own count.
        private int _openStreamCount;
        private readonly object _streamCreateLock = new object();
        private int _nextStreamId = 1;

        // Settings
        private readonly Http2Settings _localSettings;
        private readonly Http2Settings _remoteSettings = new Http2Settings();
        // Largest inbound frame accepted (RFC 9113 Section 4.2). The protocol default until the peer
        // ACKs our SETTINGS, then _localSettings.MaxFrameSize (Section 6.5.3: a value applies once
        // acknowledged). Written and read only by the read loop.
        private int _inboundMaxFrameSize = Http2Constants.DefaultMaxFrameSize;
        // What senders may use of the peer's SETTINGS (RFC 9113 Section 6.5.3, #704). _remoteSettings holds
        // the peer's latest values from the read loop; a decrease applies to senders at once, an increase
        // only when the _writeLock holder writes the SETTINGS ACK that acknowledges it, so no frame built
        // with a raised value precedes that ACK. Written under _streamCreateLock (the read loop applies
        // decreases, the ACK writer increases); senders read them under _writeLock.
        // MAX_FRAME_SIZE senders may use.
        private int _sendMaxFrameSize = Http2Constants.DefaultMaxFrameSize;
        // HEADER_TABLE_SIZE passed to the encoder (RFC 7541 Section 4.2).
        private int _sendHeaderTableSize = Http2Constants.DefaultHeaderTableSize;
        // INITIAL_WINDOW_SIZE senders may use.
        private int _sendInitialWindowSize = Http2Constants.DefaultInitialWindowSize;
        // MAX_CONCURRENT_STREAMS for new streams, read under _streamCreateLock. Starts at the limit assumed until
        // the server's SETTINGS arrive.
        private int _sendMaxConcurrentStreams = MaxConcurrentStreamsBeforeServerSettings;
        // Part of every stream send window not yet usable: the INITIAL_WINDOW_SIZE increase still waiting
        // for its ACK. Stream windows follow the peer's latest value (so WINDOW_UPDATE overflow checks stay
        // exact); senders subtract this (SendableStreamWindow). Never below _remoteSettings.InitialWindowSize
        // minus _sendInitialWindowSize: set by the read loop before it raises the windows, kept when it lowers
        // them, and set exactly by the ACK writer.
        private int _initialWindowHoldback;
        // One entry per SETTINGS frame whose ACK is queued, in queue order (guarded by _streamCreateLock):
        // the peer's values after that frame. Bounded by MaxQueuedControlFrames.
        private readonly Queue<PendingSettingsAck> _pendingSettingsAcks = new Queue<PendingSettingsAck>();

        // Flow control
        private int _connectionSendWindow = Http2Constants.DefaultInitialWindowSize;
        // The connection-level receive window and the bytes buffered against it (any thread).
        private readonly Http2ReceiveWindow _receiveWindow;
        // Send-window waiters (RFC 9113 Section 6.9, 6.9.2): one broadcast signal per connection, created
        // lazily by the first sender that blocks. Every event that can let a blocked sender continue
        // completes and clears it (WakeSendWindowWaiters); each waiter then re-checks its own windows,
        // stream completion and cancellation. Accessed only through Volatile/Interlocked.
        private TaskCompletionSource<bool> _sendWindowSignal;

        // Write serialization
        private readonly SemaphoreSlim _writeLock = new SemaphoreSlim(1, 1);

        // Outbound control frames (#686). The read loop never waits for _writeLock: SETTINGS ACK, PING
        // ACK, WINDOW_UPDATE and RST_STREAM it produces are queued here and written by the current or
        // next _writeLock holder (ReleaseWriteLockAsync, TryStartControlFrameDrain). The bound is in
        // frames; exceeding it is a connection error of type ENHANCE_YOUR_CALM (RFC 9113 Section 10.5).
        internal const int MaxQueuedControlFrames = 256;
        // Guarded by lock (_controlFrameQueue). Entries hold their payload inline (no pooled buffer).
        private readonly Queue<QueuedControlFrame> _controlFrameQueue = new Queue<QueuedControlFrame>();
        // _controlFrameQueue.Count, written under its lock and read with Volatile.Read without it.
        private int _queuedControlFrameCount;
        // Stream WINDOW_UPDATE entries in _controlFrameQueue, guarded by its lock. At most one per stream
        // (Http2Stream.AddConsumedRecvBytes), so they do not count towards MaxQueuedControlFrames: many streams
        // read while a write is held must not fail the connection (#725).
        private int _queuedStreamWindowUpdates;
        // Payload bytes of the control frame being written; used only by the _writeLock holder.
        private readonly byte[] _controlFramePayload = new byte[8];
        // HPACK encoder release (#692): 0 live, 1 requested by FinalizeResourceDispose, 2 released. The
        // encoder is disposed only by a _writeLock holder, so no Encode or header write is using its buffer.
        private int _encoderReleaseState;

        // Lifecycle
        private Task _readLoopTask;
        private Task _settingsAckTask;
        // The timer loops (Http2Connection.Timers.cs), null while they are stopped. Guarded by _streamCreateLock.
        private Task _keepAliveTask;
        private Task _maintenanceTask;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        // Peer GOAWAY (RFC 9113 Section 6.8): written by the read loop under _streamCreateLock, so stream
        // registration in DispatchAsync and the GOAWAY cut-off are ordered. _goawayReceived is also read
        // without the lock (AcceptsNewStreams). A failed or disposed connection is _cts-cancelled instead.
        private volatile bool _goawayReceived;
        private int _lastGoawayStreamId; // guarded by _streamCreateLock
        // Written by the read loop under _streamCreateLock with Volatile.Write; read with Volatile.Read,
        // with or without the lock, for the admission failure message.
        private uint _goawayErrorCode;
        private volatile bool _streamIdsExhausted;
        // The peer sent HTTP_1_1_REQUIRED on a stream or in GOAWAY (#707): written by the read loop under
        // _streamCreateLock, never cleared. The connection drains as after GOAWAY.
        private volatile bool _http11Required;
        private int _drainCloseStarted;
        private int _disposed;
        // Set once FailAllStreams queued Dispose for a failed connection (#694).
        private int _disposeScheduled;
        private static readonly WaitCallback s_disposeAfterFailure = DisposeAfterFailure;
        private int _resourcesDisposed;
        private static readonly TimeSpan DefaultSettingsAckTimeout = TimeSpan.FromSeconds(5);

        // The field block split over CONTINUATION frames that is being received, if any, with its limits and
        // its pooled buffer. Owned by the single ReadLoopAsync task, which releases it when it exits.
        private readonly Http2HeaderBlockAssembler _headerBlock;

        // Absolute ceiling on one header block (encoded and decoded) and on the advertised
        // SETTINGS_MAX_HEADER_LIST_SIZE, whatever the options say: a peer-controlled size stays bounded
        // even when MaxHeaderListSize or MaxDecodedHeaderBytes is set to int.MaxValue (#681).
        internal const int MaxHeaderBlockBytesCeiling = 4 * 1024 * 1024;

        // Completed once: true by the read loop when the peer acknowledged our SETTINGS, false when the
        // connection failed or was disposed first (FailAllStreams, after _cts was cancelled).
        private readonly TaskCompletionSource<bool> _settingsAckSignal =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TimeSpan _settingsAckTimeout;

        // True once the server's first SETTINGS frame, its connection preface (RFC 9113 Section 3.4), was
        // applied. Written by the read loop under _streamCreateLock; volatile for the readers without it.
        private volatile bool _serverSettingsApplied;
        // HandshakeFailure: the first failure wins (Interlocked), read with Volatile.Read.
        private UHttpError _handshakeFailure;

        private readonly int _perStreamReceiveBufferBytes;
        private readonly int _streamingSendBufferBytes;
        // A stream WINDOW_UPDATE is sent once this much consumed DATA is unadvertised (#725): half the stream
        // window, at least 1. Less than that is always outstanding, so a peer whose DATA was all consumed
        // still has at least half its window (all of it for a window of 1) and never waits for the rest.
        private readonly int _streamWindowUpdateThreshold;
        private readonly TimeSpan _maintenanceInterval;
        private readonly int _expectContinueTimeoutMs;
        private readonly int _streamingResponseIdleTimeoutMs;
        private readonly long _stallTimeoutMs; // set once in the constructor
        private readonly ConcurrentDictionary<int, long> _recentlyResetStreams =
            new ConcurrentDictionary<int, long>();
        // Entries in _recentlyResetStreams (RecentlyResetStreamCount), Interlocked: raised by the caller that
        // added an entry and lowered by the caller that removed one.
        private int _recentlyResetStreamCount;
        private int _streamDisposed;

        internal int PerStreamReceiveBufferBytes => _perStreamReceiveBufferBytes;
        internal int StreamingSendBufferBytes => _streamingSendBufferBytes;
        internal int MaxConnectionBufferedBytes => _receiveWindow.MaxBufferedBytes;

        /// <summary>The connection-level receive window the connection tops itself up to (#679).</summary>
        internal int ConnectionReceiveWindowTarget => _receiveWindow.Target;

        /// <summary>Flow-controlled bytes the unread response bodies of this connection hold.</summary>
        internal long ConnectionBufferedBytes => _receiveWindow.BufferedBytes;

        internal long StallTimeoutMilliseconds => _stallTimeoutMs;

        /// <summary><see cref="StreamingOptions.StreamingResponseIdleTimeoutMs"/> of this connection (0: off, #1227).</summary>
        internal int StreamingResponseIdleTimeoutMs => _streamingResponseIdleTimeoutMs;

        /// <summary>
        /// True while the connection works: initialized, not failed and not disposed. A connection that
        /// received GOAWAY stays alive while it drains the streams the peer may still process.
        /// </summary>
        public bool IsAlive =>
            !_cts.IsCancellationRequested &&
            _readLoopTask != null &&
            !_readLoopTask.IsCompleted;

        /// <summary>
        /// True when new requests may be dispatched here: alive, no GOAWAY or HTTP_1_1_REQUIRED received,
        /// stream ids left and not closing after its idle timeout.
        /// </summary>
        public bool AcceptsNewStreams =>
            !_goawayReceived &&
            !_streamIdsExhausted &&
            !_http11Required &&
            !_idleTimedOut &&
            IsAlive;

        /// <summary>
        /// Completes with true when the peer acknowledged our SETTINGS, with false when the connection failed or
        /// was disposed before that. Never faults. Requests need not wait for it (#714).
        /// </summary>
        internal Task<bool> SettingsAcknowledged => _settingsAckSignal.Task;

        /// <summary>
        /// Why the connection failed when that happened before the server's SETTINGS preface was applied, else
        /// null: the peer closed at once, stayed silent or does not speak HTTP/2. The request that dialed the
        /// connection treats it as a failed dial (Http2Dispatcher.HandOffToHttp2Async).
        /// </summary>
        internal UHttpError HandshakeFailure => Volatile.Read(ref _handshakeFailure);

        /// <summary>
        /// True for the request that dialed <paramref name="stream"/>, false when the manager gave it a
        /// connection another request dialed.
        /// </summary>
        internal bool RunsOver(Stream stream) => ReferenceEquals(_stream, stream);

        /// <summary>The <see cref="Http2ConnectionManager"/> key this connection was published under, or null.</summary>
        internal RouteKey? ManagerKey { get; set; }

        /// <summary>
        /// Runs on the read loop when the peer sends HTTP_1_1_REQUIRED, before any request observes it
        /// (#707). Set before <see cref="InitializeAsync"/>; must not throw or block.
        /// </summary>
        internal Action Http11RequiredCallback { get; set; }

        /// <summary>
        /// Creates a connection over <paramref name="stream"/>, which it owns from here on.
        /// <paramref name="testTuning"/> replaces internal limits and timers in tests only; the
        /// transport always passes null. A connection without open streams closes itself after
        /// <paramref name="connectionIdleTimeout"/> (#717); zero, the default, never does.
        /// </summary>
        public Http2Connection(
            Stream stream,
            Http2Options options,
            StreamingOptions streamingOptions,
            TestTuning testTuning = null,
            TimeSpan connectionIdleTimeout = default)
        {
            if (options == null)
            {
                throw new ArgumentNullException(nameof(options));
            }
            if (streamingOptions == null)
            {
                throw new ArgumentNullException(nameof(streamingOptions));
            }

            _stream = stream ?? throw new ArgumentNullException(nameof(stream));
            _codec = new Http2FrameCodec(stream, Http2FrameCodec.ConnectionReadBufferBytes);
            _activeStreams = new Http2ActiveStreams(this);
            _admissions = new Http2AdmissionQueue(_streamCreateLock, this);
            _hpackEncoder = new HpackEncoder();
            // Hard limit on one header block, encoded (buffered) and decoded: the larger of
            // MaxDecodedHeaderBytes and the advertised MaxHeaderListSize, so every list within the advertised
            // size is accepted and a larger one that fits is only a stream error (#681); never above
            // MaxHeaderBlockBytesCeiling.
            int maxHeaderBlockBytes = Math.Min(MaxHeaderBlockBytesCeiling,
                Math.Max(options.MaxDecodedHeaderBytes, options.MaxHeaderListSize));
            _hpackDecoder = new HpackDecoder(maxDecodedHeaderBytes: maxHeaderBlockBytes);
            _headerBlock = new Http2HeaderBlockAssembler(maxHeaderBlockBytes);
            _schemeHeader = "https";
            _localSettings = new Http2Settings(options);
            _streamingSendBufferBytes = streamingOptions.DefaultStreamingSendBufferBytes;
            int maxConnectionBufferedBytes = testTuning?.MaxConnectionBufferedBytes > 0
                ? testTuning.MaxConnectionBufferedBytes
                : streamingOptions.MaxConnectionBufferedBytes;
            _streamWindowUpdateThreshold = Math.Max(1, _localSettings.InitialWindowSize / 2);
            _receiveWindow = new Http2ReceiveWindow(
                _localSettings.InitialWindowSize, maxConnectionBufferedBytes, this);
            _perStreamReceiveBufferBytes = testTuning?.PerStreamReceiveBufferBytes > 0
                ? testTuning.PerStreamReceiveBufferBytes
                : DerivePerStreamReceiveBufferBytes(
                    streamingOptions.DefaultHttp2PerStreamReceiveBufferBytes,
                    _localSettings.InitialWindowSize,
                    _localSettings.MaxFrameSize,
                    maxConnectionBufferedBytes,
                    _receiveWindow.Target);
            _expectContinueTimeoutMs = streamingOptions.ExpectContinueTimeoutMs;
            _streamingResponseIdleTimeoutMs = streamingOptions.StreamingResponseIdleTimeoutMs;
            _stallTimeoutMs = testTuning?.StallTimeoutMilliseconds > 0
                ? testTuning.StallTimeoutMilliseconds
                : (long)TimeSpan.FromSeconds(streamingOptions.Http2StallTimeoutSeconds).TotalMilliseconds;
            _maintenanceInterval = testTuning?.MaintenanceIntervalMilliseconds > 0
                ? TimeSpan.FromMilliseconds(testTuning.MaintenanceIntervalMilliseconds)
                : DefaultMaintenanceInterval;
            _timerDelay = testTuning?.TimerDelay ?? s_systemDelay;
            _timerClock = testTuning?.TimerClock ?? s_systemClock;
            _connectionIdleTicks = Http2MonotonicClock.ToTimestampTicks(connectionIdleTimeout);
            _pingInterval = options.PingInterval;
            _liveness = new Http2LivenessProbe(options.PingTimeout, options.ReuseProbeIdleThreshold, this);
            _settingsAckTimeout = testTuning?.SettingsAckTimeoutMilliseconds > 0
                ? TimeSpan.FromMilliseconds(testTuning.SettingsAckTimeoutMilliseconds)
                : DefaultSettingsAckTimeout;
        }

        /// <summary>
        /// The per-stream receive buffer capacity (#679): the preferred size raised to the stream window and
        /// the largest frame, so a peer that respects the window never overflows it, capped at the most one
        /// stream can buffer. The connection grants no window while it buffers more than
        /// <paramref name="maxConnectionBufferedBytes"/>, so one stream holds at most that budget plus one
        /// connection window plus one frame; a larger capacity is never usable.
        /// </summary>
        internal static int DerivePerStreamReceiveBufferBytes(
            int preferredBytes,
            int initialWindowSize,
            int maxFrameSize,
            int maxConnectionBufferedBytes,
            int connectionWindowTarget)
        {
            int required = Math.Max(preferredBytes, Math.Max(initialWindowSize, maxFrameSize));
            long ceiling = (long)maxConnectionBufferedBytes + connectionWindowTarget + maxFrameSize;
            return required <= ceiling ? required : (int)ceiling;
        }

        /// <summary>
        /// Test-only replacements for limits and timers that have no public option (#521, #679). Kept out
        /// of <see cref="Http2Options"/> so they never change what a client configures; a value of 0 keeps
        /// the derived value.
        /// </summary>
        internal sealed class TestTuning
        {
            internal int PerStreamReceiveBufferBytes { get; set; }
            internal int MaxConnectionBufferedBytes { get; set; }
            internal int StallTimeoutMilliseconds { get; set; }
            internal int MaintenanceIntervalMilliseconds { get; set; }
            internal int SettingsAckTimeoutMilliseconds { get; set; }

            /// <summary>Replaces <c>Task.Delay</c> in the maintenance and keep-alive loops (a virtual clock).</summary>
            internal Func<TimeSpan, CancellationToken, Task> TimerDelay { get; set; }

            /// <summary>The <see cref="Http2MonotonicClock"/> timestamp maintenance works with.</summary>
            internal Func<long> TimerClock { get; set; }
        }

        /// <summary>
        /// Initialize the HTTP/2 connection: send preface + SETTINGS, raise the connection receive window and start
        /// the read loop. Returns without waiting for the server: RFC 9113 Section 3.4 lets the client send
        /// requests right after its preface (#714). <paramref name="ct"/> covers these writes only. The connection itself fails later when the
        /// server's preface is invalid or its SETTINGS ACK is missing at the deadline
        /// (<see cref="WatchSettingsAckAsync"/>).
        /// </summary>
        public async Task InitializeAsync(CancellationToken ct)
        {
            // Read before anything can fail the connection: a peer that closes at once gets it disposed, and
            // the token of a disposed source cannot be read any more.
            var connectionToken = _cts.Token;
            TraceCallbacksOf(connectionToken);

            // 1. Write connection preface
            await _codec.WritePrefaceAsync(ct).ConfigureAwait(false);

            // 2. Send the initial SETTINGS frame, then one WINDOW_UPDATE that raises the connection window
            // (Http2ReceiveWindow.TakeInitialCredit). Both go straight through the codec: the SETTINGS payload does
            // not fit a control frame's 8-byte struct, and ct covers these writes, not the connection token. They keep
            // the frame writer's failure policy (#695): a failed write fails the connection
            // (FailConnectionAfterWriteError). No lock: the read loop and every other writer start only after them.
            byte[] settingsPayload = _localSettings.SerializeClientSettings();
            try
            {
                await _codec.WriteFrameAsync(
                        Http2FrameType.Settings,
                        Http2FrameFlags.None,
                        0,
                        settingsPayload,
                        ct)
                    .ConfigureAwait(false);

                int connectionCredit = _receiveWindow.TakeInitialCredit();
                if (connectionCredit > 0)
                {
                    BinaryPrimitives.WriteInt32BigEndian(_controlFramePayload, connectionCredit);
                    await _codec.WriteFrameAsync(
                            Http2FrameType.WindowUpdate,
                            Http2FrameFlags.None,
                            0,
                            new ReadOnlyMemory<byte>(_controlFramePayload, 0, sizeof(int)),
                            ct)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                FailConnectionAfterWriteError(ex);
                throw;
            }

            // 3. Start the background tasks, all owned by the connection (CollectBackgroundTasks). Under the
            // monitor FailAllStreams takes: a read loop that fails at once disposes the connection only after
            // every task is recorded. None of them ends with ct, the request that dialed the connection. The
            // maintenance and keep-alive loops start with the first stream (StartStreamTimersLocked); with an idle
            // timeout the maintenance loop starts here, so a connection that never gets a stream is closed too.
            RecordIdleSince();
            lock (_streamCreateLock)
            {
                if (_connectionIdleTicks != 0)
                    StartMaintenanceLocked();
                TraceReadLoop("is queued to the thread pool");
                _readLoopTask = Task.Run(() => ReadLoopAsync(connectionToken), CancellationToken.None);
                _settingsAckTask = Task.Run(WatchSettingsAckAsync, CancellationToken.None);
            }
        }

        /// <summary>
        /// Dispatch an HTTP/2 request and wait for the handler-driven response lifecycle to complete.
        /// Callers are responsible for invoking <see cref="IHttpHandler.OnRequestStart"/> before
        /// dispatching when they bypass <see cref="RawSocketTransport"/>.
        /// </summary>
        public Task DispatchAsync(
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            CancellationToken ct) =>
            DispatchAsync(request, handler, context, ct, ct);

        /// <summary>
        /// As above; <paramref name="ct"/> may also carry the request deadline and the transport lifetime,
        /// <paramref name="callerToken"/> is the caller's own token and <paramref name="lifetimeToken"/> the
        /// transport's lifetime token (both linked into <paramref name="ct"/>). A cancellation of
        /// <paramref name="ct"/> after the response started fails the body with
        /// <see cref="UHttpErrorType.NetworkError"/> when the lifetime token fired (the transport was
        /// disposed, #1338), else with <see cref="UHttpErrorType.Timeout"/>, unless the caller cancelled.
        /// With <paramref name="signalExpectationFailedRetry"/> a 417 that arrives before any DATA was sent
        /// ends the dispatch with <see cref="ExpectationFailedRetrySignal"/>, without reaching the handler,
        /// when the request can be repeated without <c>Expect</c>
        /// (<see cref="ExpectContinueHelper.CanRepeatWithoutExpectation"/>, #391); the caller repeats it.
        /// With <paramref name="omitProxyAuthorization"/> (a request inside a CONNECT tunnel, #834) a caller
        /// <c>Proxy-Authorization</c> is not sent: it is for the proxy, never the origin (RFC 9110 Section 11.7.2).
        /// </summary>
        public Task DispatchAsync(
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            CancellationToken ct,
            CancellationToken callerToken,
            CancellationToken lifetimeToken = default,
            bool signalExpectationFailedRetry = false,
            bool omitProxyAuthorization = false)
        {
            // Two async methods, so that a request sent without waiting (the warm path) allocates only the small frame
            // that awaits its response, not everything sending needs (#1956).
            var sending = SendRequestAsync(
                request,
                handler,
                context,
                ct,
                callerToken,
                lifetimeToken,
                signalExpectationFailedRetry,
                omitProxyAuthorization);
            return sending.IsCompletedSuccessfully
                ? AwaitResponseAsync(sending.Result, null)
                : AwaitResponseAsync(default, sending.AsTask());
        }

        /// <summary>
        /// What <see cref="SendRequestAsync"/> leaves to <see cref="AwaitResponseAsync"/>, which owns it: it ends the
        /// stream's dispatch lifetime and the body hold. <see cref="Failure"/> is null once the request went out.
        /// </summary>
        private readonly struct SentRequest
        {
            internal SentRequest(Http2Stream stream, UHttpRequestBody heldContent, DispatchFailure failure)
            {
                Stream = stream;
                HeldContent = heldContent;
                Failure = failure;
            }

            /// <summary>Null when the send failed before a stream was opened.</summary>
            internal Http2Stream Stream { get; }

            internal UHttpRequestBody HeldContent { get; }

            internal DispatchFailure Failure { get; }
        }

        /// <summary>The exception that ended a dispatch, and how far the request had come. Only failures allocate one.</summary>
        private sealed class DispatchFailure
        {
            /// <summary>A failure while the request was being sent.</summary>
            internal DispatchFailure(
                Exception cause,
                bool headersSent,
                bool endStreamSent,
                bool slotReserved,
                CancellationToken requestToken,
                CancellationToken callerToken)
            {
                Cause = cause;
                RequestToken = requestToken;
                CallerToken = callerToken;
                HeadersSent = headersSent;
                EndStreamSent = endStreamSent;
                SlotReserved = slotReserved;
            }

            /// <summary>
            /// A failure of the response to a request that went out on <paramref name="stream"/>, whose dispatch
            /// lifetime the caller holds: the stream still has the request's tokens.
            /// </summary>
            internal DispatchFailure(Exception cause, Http2Stream stream)
                : this(
                    cause,
                    headersSent: true,
                    endStreamSent: true,
                    slotReserved: false,
                    stream.RequestCancellationToken,
                    stream.CallerCancellationToken)
            {
            }

            internal Exception Cause { get; }

            /// <summary>The token of the dispatch, which may also carry the deadline and the transport lifetime.</summary>
            internal CancellationToken RequestToken { get; }

            internal CancellationToken CallerToken { get; }

            internal bool HeadersSent { get; }

            /// <summary>The stream needs no RST_STREAM for the request side: END_STREAM or a reset went out.</summary>
            internal bool EndStreamSent { get; }

            /// <summary>A stream slot is still reserved for the request.</summary>
            internal bool SlotReserved { get; }
        }

        /// <summary>
        /// Sends the request, body included. An invalid request throws; every later failure is returned in
        /// <see cref="SentRequest.Failure"/> with what the caller has to clean up.
        /// </summary>
        private async ValueTask<SentRequest> SendRequestAsync(
            UHttpRequest request,
            IHttpHandler handler,
            RequestContext context,
            CancellationToken ct,
            CancellationToken callerToken,
            CancellationToken lifetimeToken,
            bool signalExpectationFailedRetry,
            bool omitProxyAuthorization)
        {
            context.SetState(TransportBehaviorFlags.SelfDrainsResponseBody, true);

            // RFC 9113 Sections 8.2.1 and 8.3: an invalid caller field (non-token or ':'-prefixed name,
            // NUL/CR/LF/CTL or surrounding whitespace in a value) fails the request here, before a stream
            // slot or id is taken and before any frame is written. Not replayable: InvalidRequest.
            ValidateRequestFields(request.Headers);
            var authority = BuildRequestAuthority(request);

            Http2Stream stream = null;
            int streamId = -1;
            bool requestHeadersSent = false;
            bool requestEndStreamSent = false;
            bool slotReserved = false;
            bool contentHeld = false;
            UHttpRequestBody content = null;

            try
            {
                bool shouldWaitForExpectContinue = ExpectContinueHelper.ShouldAwaitExpectContinue(request);
                // One body-mode decision with the HTTP/1.1 serializer (RequestBodyFraming): it sets both
                // END_STREAM on HEADERS and the only content-length sent (RFC 9113 Section 8.1.1).
                // Read once: a complete early response lets the caller dispose the request, whose Content then
                // throws, before the upload starts. The body itself is held until this dispatch ends: the
                // dispatch bridge holds only the body the send started with, and an interceptor may have
                // replaced it (#1686).
                content = request.Content;
                contentHeld = content != null && content.TryHoldForDispatch();
                var bodyWriteMode = RequestBodyFraming.Resolve(content);
                bool hasBody = shouldWaitForExpectContinue || bodyWriteMode.Kind != RequestBodyWriteKind.None;
                bool hasRequestTrailers = content != null && content.TrailerProvider != null;
                var withheldTrailers = request.WithheldTrailerNames;

                // The request token only gates acquiring the write lock. Stream-id allocation and the
                // HEADERS write share one _writeLock hold so ids reach the wire in increasing order
                // (RFC 9113 Section 5.1.1), and a request cancelled while waiting consumes no id.
                // The stream slot under the peer's MAX_CONCURRENT_STREAMS (RFC 9113 Section 5.1.2) is
                // reserved first, so a request queued for a slot never holds _writeLock.
                // Optional PING before reusing an idle connection (Http2Options.ReuseProbeIdleThreshold):
                // a dead one fails here, unsent, as not-processed, so the transport replays the request
                // on a fresh connection.
                if (_liveness.IsDueBeforeReuse)
                    await _liveness.ProbeBeforeReuseAsync(ct).ConfigureAwait(false);

                var waiter = ReserveStreamSlotOrEnqueue(ct);
                if (waiter != null)
                {
                    // Awaited here: a method of its own would cost every queued request another async frame (#1956).
                    bool admitted;
                    using (Http2AdmissionQueue.RegisterCancellation(waiter))
                    {
                        // Completed by PumpAdmissionWaitersLocked (true: slot reserved for us; false: refused)
                        // or cancelled by the token, exactly one of them.
                        admitted = await waiter.Value.Task.ConfigureAwait(false);
                    }

                    if (!admitted)
                        throw CreateNotAcceptingException(requestBodyUnused: true);
                }

                slotReserved = true;

                // Before HEADERS and outside _writeLock (it opens a file), and after the wait for a slot, in
                // which the file may grow. A failure leaves no stream behind; the slot is released below.
                if (RequestBodyFraming.NeedsEmptySourceCheck(content, bodyWriteMode))
                {
                    try
                    {
                        await RequestBodyFraming.CheckEmptySourceAsync(content, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (IsBodySourceFault(ex, ct))
                    {
                        throw Http11RequestException.FromBodySource(ex);
                    }
                }

                // A buffered body's first DATA frame goes out in the _writeLock hold of HEADERS (#720). Not with
                // Expect: 100-continue (the body waits for the response), nor where caller code runs before the
                // frame is known, which it never does under the lock: a streamed body (its source is read first)
                // and trailers (their provider decides whether the last DATA frame carries END_STREAM).
                ReadOnlyMemory<byte> bufferedBody = default;
                bool sendFirstDataWithHeaders = hasBody && !shouldWaitForExpectContinue && !hasRequestTrailers &&
                    content.TryGetBufferedData(out bufferedBody) && !bufferedBody.IsEmpty;
                // True once SendBufferedDataAsync below owns the hold and its release.
                bool writeLockPassedOn = false;

                await _writeLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    ct.ThrowIfCancellationRequested();

                    lock (_streamCreateLock)
                    {
                        // GOAWAY is applied under this monitor: a stream is either refused here (never
                        // sent, so retryable for any method) or registered before HandleGoAwayFrame scans.
                        // An idle close never gets here: the reserved slot keeps the connection.
                        if (!AcceptsNewStreamsCore())
                            throw CreateNotAcceptingException(requestBodyUnused: false);

                        // The slot was reserved against the limit in force then; a SETTINGS frame applied
                        // since may have lowered it (RFC 9113 Section 5.1.2). Opening the stream anyway
                        // would exceed the peer's limit, so the request is refused unsent (replayable).
                        if (OpenStreamCount >= _sendMaxConcurrentStreams)
                            throw CreateLimitLoweredException();

                        streamId = AllocateNextStreamId();

                        // Registered before HEADERS hit the wire: the response may arrive at once.
                        stream = Http2StreamPool.Rent(
                            streamId,
                            request,
                            handler,
                            context,
                            _remoteSettings.InitialWindowSize,
                            _localSettings.InitialWindowSize,
                            this);
                        AddActiveStreamLocked(streamId, stream);
                        _admissions.EndReservationLocked();
                        slotReserved = false;
                        StartStreamTimersLocked();
                    }

                    if (shouldWaitForExpectContinue)
                    {
                        stream.EnableExpectContinueWait(
                            signalExpectationFailedRetry &&
                            ExpectContinueHelper.CanRepeatWithoutExpectation(request));
                    }

                    var headerBlock = EncodeRequestHeaders(
                        request, authority, content, hasRequestTrailers, withheldTrailers, bodyWriteMode, omitProxyAuthorization);
                    await SendHeadersAsync(streamId, headerBlock, endStream: !hasBody)
                        .ConfigureAwait(false);
                    requestHeadersSent = true;
                    requestEndStreamSent = !hasBody;
                    if (!hasBody)
                        OnRequestEndStreamSent(stream);

                    if (sendFirstDataWithHeaders)
                    {
                        // Before the DATA write, which a peer that stops reading can hold: a cancellation
                        // must reach the stream meanwhile. Its RST_STREAM waits for this lock hold to end.
                        RegisterRequestCancellation(stream, ct, callerToken, lifetimeToken);
                        writeLockPassedOn = true;
                    }
                }
                finally
                {
                    if (!writeLockPassedOn)
                        await ReleaseWriteLockAsync().ConfigureAwait(false);
                }

                // Nothing may throw between here and SendBufferedDataAsync while the hold is passed on.
                if (!writeLockPassedOn)
                    RegisterRequestCancellation(stream, ct, callerToken, lifetimeToken);

                if (hasBody)
                {
                    bool sendRequestBody = true;
                    if (shouldWaitForExpectContinue)
                        sendRequestBody = await WaitForExpectContinueAsync(stream, ct).ConfigureAwait(false);

                    if (sendRequestBody)
                    {
                        // The upload continues after the response starts or completes, until the body
                        // ends or the stream is reset or abandoned (RFC 9113 Section 8.1). A sender left
                        // without window after a complete response abandons the body with
                        // RST_STREAM(NO_ERROR) and returns normally (#710, WaitForSendWindowAsync).
                        // An upload that fails or is cancelled leaves through the catch below.
                        long requestBodyBytesSent = writeLockPassedOn
                            ? await SendBufferedDataAsync(
                                    streamId,
                                    bufferedBody,
                                    stream,
                                    endStreamOnFinalFrame: true,
                                    ct,
                                    writeLockHeld: true)
                                .ConfigureAwait(false)
                            : await SendDataAsync(streamId, content, withheldTrailers, stream, ct).ConfigureAwait(false);

                        context.SetRequestBodyBytesSent(requestBodyBytesSent);
                        requestEndStreamSent = stream.IsLocalClosed;
                        if (!requestEndStreamSent)
                        {
                            // A cancellation aborts the upload before the uploader sees the token (a write or a
                            // body read was in progress): it leaves as a cancellation, as from the window wait.
                            // Awaiting the completion instead would wait for a handler nothing ends (#1911). The
                            // token is cancelled before Http2Stream.Cancel runs, so no such abort is missed.
                            ct.ThrowIfCancellationRequested();

                            // Stopped without END_STREAM: the stream must still end on the wire.
                            requestEndStreamSent = true;
                            await ResetStreamIfActiveAsync(streamId, stream, Http2ErrorCode.Cancel)
                                .ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        // Early final response to Expect: 100-continue (RFC 9110 Section 10.1.1): the body
                        // is never sent, and the stream ends with RST_STREAM(NO_ERROR) once the response
                        // is complete (RFC 9113 Section 8.1), so the server keeps no half-open stream.
                        context.SetRequestBodyBytesSent(0);
                        requestEndStreamSent = true;
                        if (stream.MarkLocalAbandoned())
                        {
                            await ResetStreamIfActiveAsync(streamId, stream, Http2ErrorCode.NoError)
                                .ConfigureAwait(false);
                        }
                    }

                    stream.ReleaseCancellationIfStreamingHandedOff();
                }

                context.RecordEvent("TransportH2RequestSent");
                return new SentRequest(stream, contentHeld ? content : null, failure: null);
            }
            catch (Exception ex)
            {
                return new SentRequest(
                    stream,
                    contentHeld ? content : null,
                    new DispatchFailure(
                        ex, requestHeadersSent, requestEndStreamSent, slotReserved, ct, callerToken));
            }
        }

        /// <summary>
        /// The rest of a dispatch: awaits the response of a sent request, reports a failure of either part and cleans
        /// up. <paramref name="sent"/> is ignored when <paramref name="pendingSend"/>, a send that had to wait, is not null.
        /// </summary>
        private async Task AwaitResponseAsync(SentRequest sent, Task<SentRequest> pendingSend)
        {
            if (pendingSend != null)
            {
                // Awaited as a ValueTask only to share the awaiter field with the completion below. Throws for an
                // invalid request, which left nothing to clean up.
                await new ValueTask(pendingSend).ConfigureAwait(false);
#pragma warning disable RS0030 // Completed: Result never blocks.
                sent = pendingSend.Result;
#pragma warning restore RS0030
            }

            try
            {
                var failure = sent.Failure;
                if (failure == null)
                {
                    try
                    {
                        // Request-scoped cancellation is owned by the stream's cancellation registration, which
                        // faults the stream and emits the best-effort RST_STREAM when the stream is still active.
                        await sent.Stream.CompletionTask.ConfigureAwait(false);
                        return;
                    }
                    catch (Exception ex)
                    {
                        failure = new DispatchFailure(ex, sent.Stream);
                    }
                }

                await EndFailedDispatchAsync(failure, sent.Stream).ConfigureAwait(false);
            }
            finally
            {
                if (sent.Failure != null && sent.Failure.SlotReserved)
                    ReleaseReservedStreamSlot();

                var stream = sent.Stream;
                if (stream != null)
                {
                    if (!stream.ResponseStarted)
                        RemoveActiveStream(stream.StreamId, stream);

                    stream.ReleaseCancellationRegistration();
                    stream.ReleaseDispatchLifetime();
                }

                sent.HeldContent?.ReleaseDispatchHold();
            }
        }

        /// <summary>
        /// Ends a failed dispatch on the wire and decides who hears of it: throws, unless the failure went to the
        /// response body or the handler was told already.
        /// </summary>
        private async Task EndFailedDispatchAsync(DispatchFailure failure, Http2Stream stream)
        {
            var ex = failure.Cause;
            var ct = failure.RequestToken;

            // The handler's own OnResponseError threw (#1465): it already had its terminal callback, so
            // the fault keeps its type up to RawSocketTransport.DispatchAsync, which records
            // RequestFailed once and surfaces the inner exception without calling the handler again
            // (#668, architecture.md "Handler callbacks"). Never classified, so never replayed.
            if (ex is HandlerCallbackException)
                ExceptionDispatchInfo.Capture(ex).Throw();

            // OnResponseStartAsync threw and the handler was not told: its own exception surfaces, and
            // the caller reports it once (RawSocketTransport: one OnResponseError, one RequestFailed).
            // Both faults come from the stream's completion, awaited only once the upload has ended.
            if (ex is Http2Stream.ResponseStartFaultException startFault)
                ExceptionDispatchInfo.Capture(startFault.InnerException ?? startFault).Throw();

            // End the stream on the wire first: that takes it out of the active map, so the read loop
            // delivers no further frame to it while the outcome is decided below.
            if (stream != null && failure.HeadersSent)
            {
                if (ct.IsCancellationRequested)
                {
                    // The registered callback does the same, but the upload may have seen the token first,
                    // and leaving here drops a callback that has not run yet. Whichever is first resets the
                    // stream and, once the response started, fails its body with the token's cause (the
                    // caller's cancellation, the deadline or a transport dispose, Http2Stream.Cancel).
                    HandleRequestCancellation(stream, ct);
                }
                else if (!failure.EndStreamSent)
                {
                    stream.AbortRequestBody();
                    try
                    {
                        await ResetStreamIfActiveAsync(stream.StreamId, stream, Http2ErrorCode.Cancel)
                            .ConfigureAwait(false);
                    }
                    catch
                    {
                        // Best effort only: the underlying connection may already be failing.
                    }
                }
            }

            // The one decision who hears of the failure: this dispatch (thrown below, then replayed or
            // reported through OnResponseError) only when the claim succeeds.
            if (stream != null && !stream.TryClaimUnreportedFailure())
            {
                if (stream.ResponseStarted)
                {
                    // The response started before the upload ended (RFC 9113 Section 8.1) and belongs to the
                    // handler: OnResponseError is not valid any more (#711, #1696). The failure, whatever it
                    // is (lost connection, body source, deadline), goes to the response body, which nothing
                    // else can reach once the stream left the active map (#716). A body that already failed
                    // or was received completely keeps its outcome.
                    stream.FaultResponseBody(ClassifyDispatchFailure(ex, stream));

                    // Only the caller's own cancellation still leaves the dispatch, as a cancellation.
                    failure.CallerToken.ThrowIfCancellationRequested();
                }

                // Otherwise Fail already queued OnResponseError for an earlier stream error: whatever ended
                // the dispatch since (the faulted 100-continue wait, a DATA write failed by the closing
                // connection, the request deadline), throwing it would report the request a second time or
                // replay one the caller knows as failed (#1686, #1688).
                // The completion says how the callback went: it returned, the handler threw (reported once,
                // as above), or a cancellation came before the queued report and is still to be reported
                // (OperationCanceledException).
                await AwaitHandlerOutcomeAsync(stream).ConfigureAwait(false);
                return;
            }

            // A request cancellation (or a cancel while the connection still runs) leaves unchanged. An
            // OperationCanceledException raised by the connection token (the connection was failed or
            // disposed) is a failure, mapped to a network error.
            bool cancelled = ex is OperationCanceledException &&
                (ct.IsCancellationRequested || !_cts.IsCancellationRequested);
            if (cancelled)
                ExceptionDispatchInfo.Capture(ex).Throw();

            throw ClassifyDispatchFailure(ex, stream);
        }

        /// <summary>
        /// The HPACK header block of a request (RFC 9113 Section 8.3.1). The caller holds <see cref="_writeLock"/>, which
        /// guards the encoder and its scratch list, and keeps it until the block is written.
        /// </summary>
        private ReadOnlyMemory<byte> EncodeRequestHeaders(
            UHttpRequest request,
            string authority,
            UHttpRequestBody content,
            bool hasRequestTrailers,
            IReadOnlyList<string> withheldTrailers,
            RequestBodyWriteMode bodyWriteMode,
            bool omitProxyAuthorization)
        {
            _headerListScratch.Clear();
            _headerListScratch.Add((":method", request.Method.ToUpperString()));
            _headerListScratch.Add((":scheme", _schemeHeader));
            _headerListScratch.Add((":authority", authority));
            _headerListScratch.Add((":path", request.Uri.PathAndQuery ?? "/"));

            foreach (var field in request.Headers.Fields)
            {
                var name = field.Name;
                var values = field.Values;

                // content-length is transport-owned (added below), as on HTTP/1.1: a caller
                // value that disagrees with the DATA total makes the request malformed.
                if (IsHttp2ForbiddenHeader(name) ||
                    string.Equals(name, "content-length", StringComparison.OrdinalIgnoreCase) ||
                    (omitProxyAuthorization &&
                     string.Equals(name, "proxy-authorization", StringComparison.OrdinalIgnoreCase)) ||
                    (hasRequestTrailers &&
                     string.Equals(name, "trailer", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (string.Equals(name, "te", StringComparison.OrdinalIgnoreCase))
                {
                    for (int i = 0; i < values.Count; i++)
                    {
                        if (string.Equals(values[i].Trim(), "trailers", StringComparison.OrdinalIgnoreCase))
                            _headerListScratch.Add(("te", "trailers"));
                    }
                    continue;
                }

                var lowerName = Http2FieldNames.ToLower(name);
                for (int i = 0; i < values.Count; i++)
                    _headerListScratch.Add((lowerName, values[i]));
            }

            if (hasRequestTrailers)
                AppendRequestTrailerDeclarationHeader(
                    _headerListScratch, content.DeclaredTrailerNames, withheldTrailers);

            long contentLengthHeader = RequestBodyFraming.GetContentLengthHeaderValue(request.Method, bodyWriteMode);
            if (contentLengthHeader != RequestBodyFraming.NoContentLength)
            {
                _headerListScratch.Add((
                    "content-length",
                    contentLengthHeader.ToString(CultureInfo.InvariantCulture)));
            }

            if (!request.Headers.Contains("user-agent"))
                _headerListScratch.Add(("user-agent", ProtocolDefaults.UserAgentProduct));

            return _hpackEncoder.Encode(_headerListScratch);
        }

        /// <summary>
        /// Links the request token to <paramref name="stream"/>. Called only once HEADERS are on the wire, so
        /// the cancellation RST_STREAM can never precede them (an RST_STREAM on an idle stream is a connection
        /// error, RFC 9113 Section 6.4). An already-cancelled token runs the callback here. The callback never
        /// blocks on <see cref="_writeLock"/>, so the caller may hold it.
        /// </summary>
        private static void RegisterRequestCancellation(
            Http2Stream stream,
            CancellationToken ct,
            CancellationToken callerToken,
            CancellationToken lifetimeToken)
        {
            stream.SetRequestCancellationToken(ct, callerToken, lifetimeToken);
            stream.SetCancellationRegistration(ct.Register(
                s_requestCancellationCallback,
                stream,
                useSynchronizationContext: false));
        }

        /// <summary>
        /// Maps a dispatch failure (not a handler fault) and marks what RawSocketTransport may replay.
        /// Nothing is marked once the response started (RFC 9113 Section 8.7 covers unprocessed requests
        /// only, and a replay would deliver a second OnResponseStart). A stream-scoped failure on a working
        /// connection (RST_STREAM other than REFUSED_STREAM, a request-body source error) is not marked.
        /// An upload can see the closed connection before <see cref="FailAllStreams"/> reaches its stream: when
        /// that stream's own response went over the hard header block limit, that is still the cause (#1754).
        /// </summary>
        private Exception ClassifyDispatchFailure(Exception ex, Http2Stream stream)
        {
            // The peer refused the stream, then the read loop closed the connection: the upload failed on the
            // closed connection, but the refusal decides about the replay (RFC 9113 Section 8.7, #707). A
            // body source fault stays the caller's.
            var refusal = stream?.PeerRefusal;
            if (refusal != null && !(ex is Http11RequestException))
                ex = refusal;

            var failure = ClassifyDispatchFailure(ex, stream != null && stream.ResponseStarted, _cts.IsCancellationRequested);
            if (stream != null && failure is UHttpException mapped && mapped.HttpError.Type == UHttpErrorType.NetworkError)
                return GetOverLimitError(stream.StreamId) ?? failure;

            return failure;
        }

        /// <summary>
        /// The classification itself, separated from the connection state so each branch is unit-tested
        /// (several are defensive: Fail usually aborts the upload so the dispatch completes instead).
        /// </summary>
        internal static Exception ClassifyDispatchFailure(Exception ex, bool responseStarted, bool connectionClosed)
        {
            // The 417 was answered whatever the connection did meanwhile: repeated without Expect (#391).
            if (ex is ExpectationFailedRetrySignal)
                return ex;

            if (ex is Http2RetryableRequestException retryable)
                return responseStarted ? new UHttpException(retryable.HttpError) : retryable;

            var mapped = TransportFailure.Map(ex);
            // A request body source fault is the caller's, whatever the connection did meanwhile: replaying
            // it would open the body source a second time (#1345, RFC 9113 Section 8.7).
            if (!responseStarted && connectionClosed && !(ex is Http11RequestException))
            {
                // The connection failed or was closed (read-loop error, PING timeout, dispose).
                return new Http2RetryableRequestException(mapped.HttpError, requestNotProcessed: false);
            }

            return mapped;
        }

        /// <summary>
        /// Awaits the completion after the dispatch itself failed; a fault of the handler's
        /// <see cref="IHttpHandler.OnResponseStartAsync"/> surfaces as the handler's own exception.
        /// </summary>
        private static async Task AwaitHandlerOutcomeAsync(Http2Stream stream)
        {
            try
            {
                await stream.CompletionTask.ConfigureAwait(false);
            }
            catch (Http2Stream.ResponseStartFaultException startFault)
            {
                ExceptionDispatchInfo.Capture(startFault.InnerException ?? startFault).Throw();
                throw;
            }
        }

        private async Task<bool> WaitForExpectContinueAsync(Http2Stream stream, CancellationToken ct)
        {
            if (stream == null)
                throw new ArgumentNullException(nameof(stream));

            var expectContinueTask = stream.WaitForExpectContinueAsync();
            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var timeoutTask = Task.Delay(_expectContinueTimeoutMs, delayCts.Token);

            var winner = await Task.WhenAny(expectContinueTask, timeoutTask).ConfigureAwait(false);
            if (winner == expectContinueTask)
            {
                delayCts.Cancel();
                return await expectContinueTask.ConfigureAwait(false);
            }

            // Re-check the signal task before proceeding so a near-simultaneous
            // 100/final HEADERS completion still wins over the timeout branch.
            if (expectContinueTask.IsCompleted)
            {
                delayCts.Cancel();
                return await expectContinueTask.ConfigureAwait(false);
            }

            // The first signal wins: a final response that came between the check above and this call
            // keeps its claim, and the body is not sent.
            stream.SignalExpectContinueContinue();
            return await expectContinueTask.ConfigureAwait(false);
        }

        private static void AppendRequestTrailerDeclarationHeader(
            List<(string Name, string Value)> headers,
            IReadOnlyList<string> declaredTrailerNames,
            IReadOnlyList<string> withheldTrailerNames)
        {
            var value = TrailerFieldValidator.BuildTrailerHeaderValue(declaredTrailerNames, withheldTrailerNames);
            if (value != null)
                headers.Add(("trailer", value));
        }
    }
}
