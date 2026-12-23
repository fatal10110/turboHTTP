using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.WebSocket
{
    internal sealed partial class WebSocketConnection
    {
        public Task SendTextAsync(string message, CancellationToken ct)
        {
            byte[] pooledPayload;
            int length;
            try
            {
                pooledPayload = EncodeText(message, out length);
            }
            catch (Exception ex)
            {
                // Reported by the task, as every other send failure is.
                return Task.FromException(ex);
            }

            return SendMessageAsync(
                WebSocketOpcode.Text,
                new ReadOnlyMemory<byte>(pooledPayload, 0, length),
                ct,
                pooledPayload);
        }

        /// <summary>The UTF-8 bytes of a message in a pooled buffer the caller returns; null for an empty message.</summary>
        private static byte[] EncodeText(string message, out int length)
        {
            if (message == null)
                throw new ArgumentNullException(nameof(message));

            try
            {
                length = WebSocketConstants.StrictUtf8.GetByteCount(message);
            }
            catch (Exception ex)
            {
                throw new ArgumentException("Message is not valid UTF-8 encodable text.", nameof(message), ex);
            }

            if (length == 0)
                return null;

            // Cannot fail and lose the buffer: the same string was just validated and measured.
            byte[] buffer = ByteArrayPool.Rent(length);
            length = WebSocketConstants.StrictUtf8.GetBytes(message, 0, message.Length, buffer, 0);
            return buffer;
        }

        /// <summary>
        /// Sends valid UTF-8 as a text message. The bytes are copied into a pooled buffer before this returns, as the
        /// string overload encodes them, so the caller may reuse its buffer while the send waits (#1114).
        /// </summary>
        public Task SendTextAsync(ReadOnlyMemory<byte> utf8Payload, CancellationToken ct)
        {
            if (utf8Payload.IsEmpty)
                return SendMessageAsync(WebSocketOpcode.Text, utf8Payload, ct);

            byte[] pooledPayload = ByteArrayPool.Rent(utf8Payload.Length);
            utf8Payload.CopyTo(pooledPayload);
            return SendMessageAsync(
                WebSocketOpcode.Text,
                new ReadOnlyMemory<byte>(pooledPayload, 0, utf8Payload.Length),
                ct,
                pooledPayload);
        }

        public Task SendBinaryAsync(ReadOnlyMemory<byte> payload, CancellationToken ct)
        {
            return SendMessageAsync(WebSocketOpcode.Binary, payload, ct);
        }

        public async ValueTask<WebSocketMessage> ReceiveAsync(CancellationToken ct)
        {
            ThrowIfDisposed();

            // Closed still drains (#217): FinalizeClose completes the queue before the Closed transition,
            // so messages that arrived ahead of the peer's close frame are returned first and the
            // completed queue then reports ConnectionClosed.
            var state = State;
            var queue = _receiveQueue;
            if (state != WebSocketState.Open &&
                state != WebSocketState.Closing &&
                !(state == WebSocketState.Closed && queue != null))
            {
                throw new InvalidOperationException(
                    "ReceiveAsync requires Open, Closing, or Closed state. Current state: " + state + ".");
            }

            try
            {
                return await queue.DequeueAsync(ct).ConfigureAwait(false);
            }
            catch (AsyncQueueCompletedException ex)
            {
                var closeStatus = ReadCloseStatus();
                throw new WebSocketException(
                    WebSocketError.ConnectionClosed,
                    "WebSocket connection is closed.",
                    ex,
                    closeStatus?.Code,
                    closeStatus?.Reason);
            }
        }

        public async Task CloseAsync(WebSocketCloseCode code, string reason, CancellationToken ct)
        {
            ThrowIfDisposed();

            if (!WebSocketConstants.ValidateCloseCode((int)code, allowReservedLocal: false))
            {
                throw new WebSocketException(
                    WebSocketError.InvalidCloseCode,
                    "Close code is not valid for wire transmission.");
            }

            // Before any state change (#1121): a reason the Close frame cannot encode would otherwise fail the
            // write after Open -> Closing, leaving the connection half-closed with no Close frame sent.
            ValidateCloseReason(reason);

            var state = State;
            if (state == WebSocketState.None || state == WebSocketState.Connecting)
            {
                throw new InvalidOperationException(
                    "CloseAsync requires Open, Closing, or Closed state. Current state: " + state + ".");
            }

            await CloseCoreAsync(code, reason, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// The reason check of the <see cref="WebSocketCloseStatus"/> constructor and the Close frame writer: the
        /// reason must be UTF-8 encodable (no lone surrogate); a longer one is truncated at a code point boundary
        /// to the 123 bytes a control frame leaves for it (RFC 6455 section 5.5.1).
        /// </summary>
        private static void ValidateCloseReason(string reason)
        {
            if (string.IsNullOrEmpty(reason))
                return;

            try
            {
                _ = WebSocketConstants.GetTruncatedCloseReasonByteCount(reason, out _);
            }
            catch (Exception ex)
            {
                throw new ArgumentException("Close reason is not valid UTF-8 encodable text.", nameof(reason), ex);
            }
        }

        /// <summary>
        /// The closing handshake (RFC 6455 section 7.1.2) behind <see cref="CloseAsync"/> and
        /// <see cref="DisposeAsync"/>. It does not check <c>_disposed</c>: <see cref="DisposeAsync"/> marks the
        /// connection disposed first, so concurrent sends fail, and then still sends its Close frame (#301).
        /// The caller validated <paramref name="code"/>. A None or Connecting connection is left to the caller.
        /// </summary>
        private async Task CloseCoreAsync(WebSocketCloseCode code, string reason, CancellationToken ct)
        {
            var state = State;
            if (state == WebSocketState.Closed || state == WebSocketState.None || state == WebSocketState.Connecting)
                return;

            if (state == WebSocketState.Open)
            {
                _ = TryTransitionState(WebSocketState.Open, WebSocketState.Closing);
            }

            // #1123: from here the receive loop stops waiting for room in a full receive queue, so it reaches the
            // peer's Close instead of holding the closing handshake until CloseHandshakeTimeout.
            _localCloseStarted.TrySetResult(true);

            // Zero means no limit, as on the reply and protocol-error paths (#1122): only ct bounds the close.
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(GetCloseHandshakeLimit(_options));
            var closeToken = timeoutCts.Token;

            bool timedOut = false;
            try
            {
                // A Close write stalled on TCP backpressure can ignore its token, and so can the frame lock held by
                // a stalled data write (#1374). When the close token fires (the handshake timeout, or the caller's
                // token, which carries DisposeAsync's budget) the connection is aborted, as SendCloseAndFinalizeAsync
                // does: disposing the stream faults the write (RFC 6455 section 7.1.1). Only the send is covered;
                // the wait for the peer's Close below honours the token itself.
                using (closeToken.Register(
                    static state =>
                    {
                        var (connection, callerToken) = ((WebSocketConnection, CancellationToken))state;
                        if (callerToken.IsCancellationRequested)
                            connection.AbortCanceledClose();
                        else
                            connection.AbortCore(validateDisposed: false);
                    },
                    (this, ct)))
                {
                    await SendCloseFrameIfNeededAsync(code, reason, closeToken).ConfigureAwait(false);
                }

                await AwaitWithCancellation(_remoteCloseTcs.Task, closeToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException || closeToken.IsCancellationRequested)
            {
                // One clause (IL2CPP filtered-try behavior, #320). A write faulted by the abort above surfaces as a
                // SendFailed WebSocketException; once the close token fired it means the same as a cancellation.
                if (!ct.IsCancellationRequested)
                {
                    timedOut = true;
                }
                else
                {
                    // A canceled close must not leave the connection half-closed in Closing (#86).
                    AbortCanceledClose();
                    if (ex is OperationCanceledException)
                        throw;

                    throw new OperationCanceledException(
                        "WebSocket close was canceled; the connection was aborted.", ex, ct);
                }
            }

            if (timedOut)
            {
                AbortCore(validateDisposed: false);
                return;
            }

            // The peer's Close arrived. The receive loop now waits, bounded by CloseHandshakeTimeout, for
            // the server to close TCP first (RFC 6455 section 7.1.1) and then finalizes.
            var receiveLoopTask = Volatile.Read(ref _receiveLoopTask);
            if (receiveLoopTask != null)
            {
                try
                {
                    await AwaitWithCancellation(receiveLoopTask, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    AbortCanceledClose();
                    throw;
                }
            }

            var closeStatus = ReadCloseStatus() ?? new WebSocketCloseStatus(code, reason ?? string.Empty);

            FinalizeClose(closeStatus, null);
        }

        private void AbortCanceledClose()
        {
            FinalizeClose(
                new WebSocketCloseStatus(WebSocketCloseCode.AbnormalClosure),
                new WebSocketException(
                    WebSocketError.ConnectionClosed,
                    "WebSocket close was canceled; the connection was aborted."));
        }

        private async Task ReceiveLoopAsync(CancellationToken ct)
        {
            // #1652: a transport whose reads complete at once would otherwise run the loop, and with it the close
            // events, on the stack of the ConnectAsync call that starts it. Once per connection, not per frame.
            await new ThreadPoolHop();

            // The loop holds a resource reference so FinalizeClose on another thread cannot dispose the
            // extensions or reset the assembler while a frame is being processed (#84).
            if (!TryAcquireResources())
                return;

            try
            {
                await ReceiveLoopCoreAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                // The loop owns the reader's receive buffer and no read is in flight here (#1147). FinalizeClose
                // must not release it: a read may still be pending on the stream it just disposed.
                _frameReader.Dispose();
                ReleaseResources();
            }
        }

        private async Task ReceiveLoopCoreAsync(CancellationToken ct)
        {
            try
            {
                bool closeFrameReceived = false;
                bool eofWithoutCloseFrame = false;
                while (!ct.IsCancellationRequested)
                {
                    var stream = Volatile.Read(ref _stream);
                    if (stream == null)
                        break;

                    var frameLease = await _frameReader.ReadAsync(
                        UnwrapDrainedStream(stream),
                        _messageAssembler,
                        ct).ConfigureAwait(false);

                    if (frameLease == null)
                    {
                        if (State == WebSocketState.Closing)
                        {
                            eofWithoutCloseFrame = true;
                            break;
                        }

                        throw new IOException("Unexpected end of stream while reading WebSocket frame.");
                    }

                    // The last frame of a message is counted together with its message, in one locked call (#1156);
                    // every other frame is counted here, as it arrives.
                    int frameByteCount = frameLease.FrameByteCount;
                    bool frameCounted = frameLease.Frame.IsControlFrame || !frameLease.Frame.IsFinal;
                    if (frameCounted)
                        _metrics?.RecordFrameReceived(frameByteCount);

                    if (frameLease.Frame.IsControlFrame)
                    {
                        bool shouldClose = await HandleControlFrameAsync(frameLease, ct).ConfigureAwait(false);

                        if (shouldClose)
                        {
                            closeFrameReceived = true;
                            break;
                        }

                        TouchActivity(applicationMessage: false);
                        continue;
                    }

                    WebSocketAssembledMessage assembledMessage = null;
                    int compressedSize = 0;
                    bool publishDue = false;
                    try
                    {
                        if (!_messageAssembler.TryAssemble(frameLease, out assembledMessage))
                            continue;

                        if (assembledMessage == null)
                            continue;

                        if (IsCompressionRsvBitSet(assembledMessage.RsvBits))
                            compressedSize = assembledMessage.PayloadLength;

                        using var transformedInbound = ApplyInboundExtensions(assembledMessage);
                        string decodedText = null;
                        var buffer = AcquireMessagePayloadBuffer(
                            assembledMessage,
                            transformedInbound,
                            out int payloadLength,
                            out bool pooled);

                        if (assembledMessage.Opcode == WebSocketOpcode.Text)
                        {
                            try
                            {
                                decodedText = payloadLength == 0
                                    ? string.Empty
                                    : WebSocketConstants.StrictUtf8.GetString(buffer, 0, payloadLength);
                            }
                            catch (Exception ex)
                            {
                                if (pooled)
                                    ByteArrayPool.Return(buffer);

                                throw new WebSocketProtocolException(
                                    WebSocketError.InvalidUtf8,
                                    "Received text frame payload is not valid UTF-8.",
                                    WebSocketCloseCode.InvalidPayload,
                                    ex);
                            }
                        }

                        var messageType = assembledMessage.Opcode == WebSocketOpcode.Text
                            ? WebSocketMessageType.Text
                            : WebSocketMessageType.Binary;

                        var wsMessage = new WebSocketMessage(messageType, buffer, payloadLength, decodedText, pooled);

                        // Count the message and touch activity before it enters the delivery queue: once queued,
                        // ReceiveAsync can return it on another thread, and the consumer must see it counted (#1271).
                        // A parked enqueue therefore counts a message the application has not dequeued yet.
                        var metrics = _metrics;
                        if (metrics != null)
                        {
                            publishDue = metrics.RecordMessageReceived(
                                frameByteCount,
                                compressedSize,
                                _options.MetricsUpdateMessageInterval,
                                _options.MetricsUpdateInterval);
                        }

                        frameCounted = true;
                        TouchActivity(applicationMessage: true);

                        try
                        {
                            if (!_receiveQueue.TryEnqueue(wsMessage))
                            {
                                // The time interval can elapse while the delivery is parked: check again after it.
                                publishDue = true;

                                // Restart the idle timer once a parked delivery completes, as before the reorder.
                                if (await EnqueueWhileParkedAsync(wsMessage, ct).ConfigureAwait(false))
                                    TouchActivity(applicationMessage: true);
                            }
                        }
                        catch
                        {
                            wsMessage.Dispose();
                            throw;
                        }

                        var enqueuedHook = MessageEnqueuedTestHook;
                        if (enqueuedHook != null)
                            await enqueuedHook().ConfigureAwait(false);
                    }
                    finally
                    {
                        // A rejected message (assembly, inflate, UTF-8) still counts its last frame, before the
                        // failure is handled and reported.
                        if (!frameCounted)
                            _metrics?.RecordFrameReceived(frameByteCount, compressedSize);

                        assembledMessage?.Dispose();
                    }

                    // #1118: after the message's try block; WebSocketCallbacks isolates a throwing handler.
                    if (publishDue)
                        TryPublishMetricsUpdate();
                }

                if (eofWithoutCloseFrame)
                {
                    // RFC 6455 section 7.1.5: the transport closed and no Close frame was received, so the
                    // connection close code is 1006, not a clean 1000 (#1124).
                    FinalizeClose(
                        new WebSocketCloseStatus(WebSocketCloseCode.AbnormalClosure),
                        new WebSocketException(
                            WebSocketError.ConnectionClosed,
                            "The server closed the connection without sending a Close frame."));
                    return;
                }

                if (closeFrameReceived)
                    await AwaitServerTransportCloseAsync(ct).ConfigureAwait(false);

                var finalStatus = ReadCloseStatus() ?? new WebSocketCloseStatus(WebSocketCloseCode.NormalClosure);
                FinalizeClose(finalStatus, null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Expected during close/dispose.
            }
            catch (WebSocketProtocolException ex)
            {
                await TryHandleProtocolErrorAsync(ex, ct).ConfigureAwait(false);
            }
            catch (WebSocketException ex) when (
                ex.Error == WebSocketError.DecompressionFailed ||
                ex.Error == WebSocketError.DecompressedMessageTooLarge)
            {
                // RFC 6455 section 7.4.1: 1009 for a message too big to process; 1007 for a compressed payload
                // that does not inflate, data not consistent with the message (RFC 7692 names no code) (#1125).
                var protocolEx = new WebSocketProtocolException(
                    ex.Error,
                    ex.Message,
                    ex.Error == WebSocketError.DecompressedMessageTooLarge
                        ? WebSocketCloseCode.MessageTooBig
                        : WebSocketCloseCode.InvalidPayload,
                    ex);

                await TryHandleProtocolErrorAsync(protocolEx, ct).ConfigureAwait(false);
            }
            catch (SocketException ex)
            {
                if (!ct.IsCancellationRequested)
                {
                    var wsEx = new WebSocketException(
                        WebSocketError.ReceiveFailed,
                        "Socket error while receiving WebSocket frames.",
                        ex);

                    FinalizeClose(new WebSocketCloseStatus(WebSocketCloseCode.AbnormalClosure), wsEx);
                }
            }
            catch (IOException ex)
            {
                if (!ct.IsCancellationRequested)
                {
                    var wsEx = new WebSocketException(
                        WebSocketError.ReceiveFailed,
                        "I/O error while receiving WebSocket frames.",
                        ex);

                    FinalizeClose(new WebSocketCloseStatus(WebSocketCloseCode.AbnormalClosure), wsEx);
                }
            }
            catch (Exception ex)
            {
                var wsEx = ex as WebSocketException ??
                    new WebSocketException(WebSocketError.ReceiveFailed, ex.Message, ex);

                FinalizeClose(new WebSocketCloseStatus(WebSocketCloseCode.AbnormalClosure), wsEx);
            }
        }

        private async Task<bool> HandleControlFrameAsync(WebSocketFrameReadLease frameLease, CancellationToken ct)
        {
            try
            {
                var frame = frameLease.Frame;

                if (frame.Opcode == WebSocketOpcode.Ping)
                {
                    // Takes only the frame lock, so it goes out between the fragments of a large
                    // in-flight message instead of waiting for all of it (RFC 6455 section 5.4, #86).
                    await WriteFrameLockedAsync(
                        OutboundFrame.Control(WebSocketOpcode.Pong, frame.Payload),
                        allowClosingState: true,
                        applicationMessage: false,
                        messageStarted: false,
                        ct).ConfigureAwait(false);

                    _metrics?.RecordFrameSent(CalculateFrameWireLength(frame.Payload.Length, masked: true));
                    TryPublishMetricsUpdate();
                    return false;
                }

                if (frame.Opcode == WebSocketOpcode.Pong)
                {
                    // #1130: the Ping this Pong may answer is read before the Pong is published (_lastPongTimestamp,
                    // _pongWaiter): the keep-alive loop publishes its next Ping only after it saw this Pong, so a
                    // timely echo is always matched against its own Ping, however late this thread runs on.
                    var lastPing = Volatile.Read(ref _lastPing);
                    long pongTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                    Interlocked.Exchange(ref _lastPongTimestamp, pongTimestamp);
                    // RFC 6455 section 5.5.3: a Pong echoes its Ping's payload, here the 8-byte keep-alive counter.
                    bool hasPongCounter = frame.Payload.Length == 8;
                    long pongCounter = hasPongCounter
                        ? unchecked((long)BinaryPrimitives.ReadUInt64BigEndian(frame.Payload.Span))
                        : 0;

                    Interlocked.Exchange(ref _pongWaiter, null)?.TrySetResult(pongTimestamp);
                    _metrics?.RecordPongReceived();

                    // #1126: read once; FinalizeClose (an Abort on another thread) clears the field.
                    // #1130: an RTT sample only for the Pong that echoes the last Ping's counter, against that Ping's
                    // timestamp; an unsolicited Pong or a stale echo is no measurement.
                    var healthMonitor = Volatile.Read(ref _healthMonitor);
                    if (healthMonitor != null &&
                        hasPongCounter &&
                        lastPing != null &&
                        lastPing.Counter == pongCounter &&
                        pongTimestamp >= lastPing.Timestamp)
                    {
                        var rtt = ElapsedBetweenStopwatch(lastPing.Timestamp, pongTimestamp);
                        healthMonitor.RecordRttSample(rtt);
                    }

                    TryPublishMetricsUpdate();

                    return false;
                }

                if (frame.Opcode == WebSocketOpcode.Close)
                {
                    var remoteStatus = ParseCloseStatus(frame.Payload);

                    // RFC 6455 section 7.1.5: the first valid Close received is the connection close code, also
                    // when the reply below fails or times out (#1127). Published whole (#1126) before a waiting
                    // CloseAsync is released, so it reads this status.
                    Interlocked.CompareExchange(ref _receivedCloseStatus, new CloseStatusHolder(remoteStatus), null);
                    _remoteCloseTcs.TrySetResult(remoteStatus);

                    if (State == WebSocketState.Open)
                        _ = TryTransitionState(WebSocketState.Open, WebSocketState.Closing);

                    // RFC 6455 section 5.5.1: the reply echoes the received status code; a Close without
                    // a body (1005 locally, never sent on the wire, 7.4.1) is answered with an empty one.
                    WebSocketCloseCode? replyCode = remoteStatus.Code == WebSocketCloseCode.NoStatusReceived
                        ? (WebSocketCloseCode?)null
                        : remoteStatus.Code;

                    using var replyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    replyCts.CancelAfter(GetCloseHandshakeLimit(_options));

                    // The reply can stall on TCP backpressure and ignore its token like CloseAsync's own Close
                    // write (#1374): when the reply budget expires the connection is aborted, which disposes the
                    // stream and faults the write, so this loop ends and a CloseAsync waiting on it returns.
                    using (replyCts.Token.Register(
                        static state => ((WebSocketConnection)state).AbortCore(validateDisposed: false),
                        this))
                    {
                        await SendCloseFrameIfNeededAsync(replyCode, string.Empty, replyCts.Token)
                            .ConfigureAwait(false);
                    }

                    return true;
                }

                throw new WebSocketProtocolException(
                    WebSocketError.ProtocolViolation,
                    "Unsupported control frame opcode.");
            }
            finally
            {
                frameLease.Dispose();
            }
        }

        private WebSocketCloseStatus ParseCloseStatus(ReadOnlyMemory<byte> payload)
        {
            if (payload.Length == 0)
                return new WebSocketCloseStatus(WebSocketCloseCode.NoStatusReceived);

            if (payload.Length == 1)
            {
                throw new WebSocketProtocolException(
                    WebSocketError.InvalidFrame,
                    "Close frame payload of 1 byte is invalid.",
                    WebSocketCloseCode.ProtocolError);
            }

            ushort code = BinaryPrimitives.ReadUInt16BigEndian(payload.Span.Slice(0, 2));
            if (!WebSocketConstants.ValidateCloseCode(code, allowReservedLocal: false))
            {
                throw new WebSocketProtocolException(
                    WebSocketError.InvalidCloseCode,
                    "Received invalid close status code.",
                    WebSocketCloseCode.ProtocolError);
            }

            string reason = string.Empty;
            if (payload.Length > 2)
            {
                try
                {
                    reason = WebSocketConstants.StrictUtf8.GetString(payload.Slice(2).Span);
                }
                catch (Exception ex)
                {
                    throw new WebSocketProtocolException(
                        WebSocketError.InvalidUtf8,
                        "Close frame reason is not valid UTF-8.",
                        WebSocketCloseCode.InvalidPayload,
                        ex);
                }
            }

            return new WebSocketCloseStatus((WebSocketCloseCode)code, reason);
        }

        private async Task TryHandleProtocolErrorAsync(WebSocketProtocolException ex, CancellationToken ct)
        {
            // The specific error the reader or assembler raised stays observable (#1139).
            var error = new WebSocketException(
                ex.Error,
                ex.Message,
                ex,
                ex.CloseCode);

            await SendCloseAndFinalizeAsync(new WebSocketCloseStatus(ex.CloseCode), error, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Fails the connection with <paramref name="error"/> after a best-effort Close frame carrying
        /// <paramref name="status"/> (RFC 6455 section 7.1.7): used on protocol violations and on an idle timeout.
        /// </summary>
        private async Task SendCloseAndFinalizeAsync(
            WebSocketCloseStatus status,
            WebSocketException error,
            CancellationToken ct)
        {
            // The Close waits for an in-flight message and the frame lock, either of which a data write stalled
            // on TCP backpressure can hold indefinitely: bound it by CloseHandshakeTimeout (#1129). On timeout
            // the connection is finalized, and disposing the stream faults a write that ignores the token.
            using var closeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            closeCts.CancelAfter(GetCloseHandshakeLimit(_options));

            using var finalizeOnTimeout = closeCts.Token.Register(
                static state =>
                {
                    var (connection, closeStatus, terminal) =
                        ((WebSocketConnection, WebSocketCloseStatus, WebSocketException))state;
                    connection.FinalizeClose(closeStatus, terminal);
                },
                (this, status, error));

            try
            {
                if (State == WebSocketState.Open)
                    _ = TryTransitionState(WebSocketState.Open, WebSocketState.Closing);

                await SendCloseFrameIfNeededAsync(status.Code, status.Reason ?? string.Empty, closeCts.Token)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Best effort: the connection is finalized below either way.
            }

            FinalizeClose(status, error);
        }

        /// <summary>
        /// Waits, bounded by <c>CloseHandshakeTimeout</c> (zero: no limit), for the server to close the TCP connection after
        /// the Close exchange (RFC 6455 section 7.1.1: the server closes first; the client may close after a
        /// timeout). Anything the server still sends is discarded.
        /// </summary>
        private async Task AwaitServerTransportCloseAsync(CancellationToken ct)
        {
            var stream = Volatile.Read(ref _stream);
            if (stream == null)
                return;

            // Zero means no limit, as in CloseCoreAsync (#1122): only ct (close or dispose) ends the wait.
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var timerHook = TransportCloseTimerTestHook;
            if (timerHook != null)
                timerHook(timeoutCts);
            else
                timeoutCts.CancelAfter(GetCloseHandshakeLimit(_options));

            // Disposing the stream faults a read the platform does not cancel (#226), so the read below
            // always completes before its buffer is returned. The read is the receive loop's: it is
            // recorded until the loop ended before the stream closes under it (#375).
            using var closeOnTimeout = timeoutCts.Token.Register(
                static state =>
                {
                    var (connection, closing) = ((WebSocketConnection, Stream))state;
                    connection.TrackAbandonedReceiveLoop();
                    SafeDispose(closing);
                },
                (this, stream));

            byte[] buffer = ByteArrayPool.Rent(256);
            try
            {
                while (await stream.ReadAsync(buffer, 0, buffer.Length, timeoutCts.Token).ConfigureAwait(false) > 0)
                {
                }
            }
            catch (Exception)
            {
                // Timeout, abort or reset: the close handshake itself already completed.
            }
            finally
            {
                ByteArrayPool.Return(buffer);
            }
        }

        private Task SendCloseFrameIfNeededAsync(WebSocketCloseCode? code, string reason, CancellationToken ct)
        {
            if (Interlocked.CompareExchange(ref _closeFrameSent, 1, 0) != 0)
                return Task.CompletedTask;

            return SendCloseFrameAsync(code, reason, ct);
        }

        private async Task SendCloseFrameAsync(WebSocketCloseCode? code, string reason, CancellationToken ct)
        {
            // The Close frame waits for an in-flight data message instead of cutting it short: no data frame
            // may follow it (RFC 6455 section 5.5.1), and the current message may be finished first.
            await _messageLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await WriteFrameLockedAsync(
                    OutboundFrame.Close(code, reason),
                    allowClosingState: true,
                    applicationMessage: false,
                    messageStarted: false,
                    ct).ConfigureAwait(false);
            }
            finally
            {
                _messageLock.Release();
            }

            int closePayloadLength = code.HasValue ? GetClosePayloadLength(reason) : 0;
            _metrics?.RecordFrameSent(CalculateFrameWireLength(closePayloadLength, masked: true));
            TryPublishMetricsUpdate();
        }

        /// <summary>
        /// Sends one message. <paramref name="pooledPayload"/>, when given, is the pooled buffer behind
        /// <paramref name="payload"/>: it is owned from here on and returned once, when the send is over.
        /// </summary>
        private async Task SendMessageAsync(
            WebSocketOpcode opcode,
            ReadOnlyMemory<byte> payload,
            CancellationToken ct,
            byte[] pooledPayload = null)
        {
            try
            {
                ThrowIfDisposed();
                ThrowIfCannotSend(allowClosingState: false);

                // The caller token may cancel the wait for the message lock and anything before the first byte.
                await _messageLock.WaitAsync(ct).ConfigureAwait(false);
                bool resourcesHeld = false;
                bool publishDue;
                try
                {
                    ThrowIfCannotSend(allowClosingState: false);

                    if (!TryAcquireResources())
                        throw CreateClosedException();
                    resourcesHeld = true;

                    publishDue = await WriteMessageWithExtensionsAsync(opcode, payload, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (
                    (ex is WebSocketException failed &&
                     (failed.Error == WebSocketError.CompressionFailed ||
                      failed.Error == WebSocketError.ProtocolViolation)) ||
                    (resourcesHeld &&
                     !(ex is WebSocketException) &&
                     !(ex is ArgumentException) &&
                     !(ex is OperationCanceledException)))
                {
                    // One clause: under IL2CPP an exception thrown by an earlier clause of a filtered try is
                    // caught by a later one (#320).
                    if (ex is WebSocketException extensionFailure)
                    {
                        // The outbound extension state can no longer be trusted.
                        FinalizeClose(new WebSocketCloseStatus(WebSocketCloseCode.AbnormalClosure), extensionFailure);
                        throw;
                    }

                    var wsEx = new WebSocketException(
                        WebSocketError.SendFailed,
                        "Unexpected error while sending message; the connection was aborted.",
                        ex);
                    FinalizeClose(new WebSocketCloseStatus(WebSocketCloseCode.AbnormalClosure), wsEx);
                    throw wsEx;
                }
                finally
                {
                    if (resourcesHeld)
                        ReleaseResources();

                    _messageLock.Release();
                }

                // #1118: raised after the message lock is released and outside the send's failure handling, so a slow
                // handler holds no other sender and a handler cannot turn a sent message into a failed send.
                if (publishDue)
                    TryPublishMetricsUpdate();
            }
            finally
            {
                if (pooledPayload != null)
                    ByteArrayPool.Return(pooledPayload);
            }
        }

        /// <summary>
        /// Writes a (possibly extension-transformed) message as one frame or as fragments, each through the
        /// frame lock, so control frames can be injected between fragments (RFC 6455 section 5.4, #86). The
        /// caller holds the message lock, so no other data frame can interleave.
        /// </summary>
        private Task WriteMessageFramesAsync(
            WebSocketOpcode opcode,
            ReadOnlyMemory<byte> payload,
            byte rsvBits,
            CancellationToken ct)
        {
            // With an extension active the outbound state (permessage-deflate context takeover, RFC 7692
            // section 7.2.1) already includes this message, so it is committed before its first byte: a
            // cancellation from here aborts instead of leaving the peer's decompressor out of step.
            bool committed = _activeExtensions.Count > 0;

            int threshold = _options.FragmentationThreshold;
            if (payload.Length <= threshold)
            {
                return WriteFrameLockedAsync(
                    OutboundFrame.Data(opcode, isFinal: true, payload, rsvBits),
                    allowClosingState: true,
                    applicationMessage: true,
                    messageStarted: committed,
                    ct);
            }

            return WriteFragmentsAsync(opcode, payload, rsvBits, threshold, committed, ct);
        }

        private async Task WriteFragmentsAsync(
            WebSocketOpcode opcode,
            ReadOnlyMemory<byte> payload,
            byte rsvBits,
            int threshold,
            bool committed,
            CancellationToken ct)
        {
            int offset = 0;
            while (offset < payload.Length)
            {
                int fragmentLength = Math.Min(threshold, payload.Length - offset);
                bool first = offset == 0;
                bool isFinal = offset + fragmentLength >= payload.Length;

                await WriteFrameLockedAsync(
                    OutboundFrame.Data(
                        first ? opcode : WebSocketOpcode.Continuation,
                        isFinal,
                        payload.Slice(offset, fragmentLength),
                        first ? rsvBits : (byte)0),
                    allowClosingState: true,
                    applicationMessage: true,
                    messageStarted: committed || !first,
                    ct).ConfigureAwait(false);

                offset += fragmentLength;
            }
        }

        /// <summary>
        /// The single frame-write funnel: every frame goes through the frame lock and a resource reference,
        /// so FinalizeClose on another thread never disposes the writer under it (#84).
        /// </summary>
        private async Task WriteFrameLockedAsync(
            OutboundFrame frame,
            bool allowClosingState,
            bool applicationMessage,
            bool messageStarted,
            CancellationToken ct)
        {
            // The caller token may cancel the wait for the frame lock and anything before the first byte of a
            // message. Once bytes are on the wire a partial frame or message cannot be recovered (RFC 6455
            // 5.2, 5.4), so any failure from that point aborts the connection instead of leaving it Open (#79).
            bool lockHeld = false;
            bool resourcesHeld = false;
            bool writeStarted = messageStarted;
            try
            {
                if (applicationMessage)
                {
                    await _sendLock.WaitAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    Interlocked.Increment(ref _controlFramesWaiting);
                    try
                    {
                        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _controlFramesWaiting);
                    }
                }

                lockHeld = true;

                ThrowIfCannotSend(allowClosingState);

                if (!TryAcquireResources())
                    throw CreateClosedException();
                resourcesHeld = true;

                var stream = Volatile.Read(ref _stream);
                var writer = Volatile.Read(ref _frameWriter);
                if (stream == null || writer == null)
                {
                    throw new WebSocketException(WebSocketError.ConnectionClosed, "WebSocket stream is unavailable.");
                }

                ct.ThrowIfCancellationRequested();
                writeStarted = true;
                await frame.WriteAsync(writer, stream, ct).ConfigureAwait(false);
                TouchActivity(applicationMessage);
            }
            catch (Exception ex) when (
                ex is IOException ||
                ex is SocketException ||
                (writeStarted && !(ex is WebSocketException) && !(ex is ArgumentException)))
            {
                // One clause: under IL2CPP an exception thrown by an earlier clause of a filtered try is
                // caught by a later one, which mapped a control-frame cancellation to SendFailed (#320).
                // ArgumentException is argument validation before any byte is written; a stream disposed
                // by a concurrent abort surfaces here as ObjectDisposedException and is mapped (#84).
                WebSocketException wsEx;
                if (ex is IOException)
                {
                    wsEx = new WebSocketException(WebSocketError.SendFailed, "I/O error while sending frame.", ex);
                }
                else if (ex is SocketException)
                {
                    wsEx = new WebSocketException(WebSocketError.SendFailed, "Socket error while sending frame.", ex);
                }
                else if (ex is OperationCanceledException)
                {
                    wsEx = new WebSocketException(
                        WebSocketError.SendFailed,
                        "Send was cancelled after the frame was started; the connection was aborted.",
                        ex);
                }
                else
                {
                    wsEx = new WebSocketException(
                        WebSocketError.SendFailed,
                        "Unexpected error while sending frame; the connection was aborted.",
                        ex);
                }

                FinalizeClose(new WebSocketCloseStatus(WebSocketCloseCode.AbnormalClosure), wsEx);

                // Control-frame callers (close handshake timeout, keep-alive shutdown) handle cancellation.
                if (ex is OperationCanceledException && !applicationMessage)
                    throw;

                throw wsEx;
            }
            finally
            {
                if (resourcesHeld)
                    ReleaseResources();

                if (lockHeld)
                    _sendLock.Release();
            }
        }

        /// <summary>
        /// None/Connecting is a usage error (InvalidOperationException). A connection that is closing or
        /// closed fails sends with <see cref="WebSocketException"/>, whichever side of a concurrent abort,
        /// pong timeout or close the send lands on (#84).
        /// </summary>
        private void ThrowIfCannotSend(bool allowClosingState)
        {
            var state = State;
            if (state == WebSocketState.None || state == WebSocketState.Connecting)
                throw new InvalidOperationException("Cannot send in state " + state + ".");

            if (state == WebSocketState.Closed)
                throw CreateClosedException();

            if (!allowClosingState &&
                (state != WebSocketState.Open || Volatile.Read(ref _closeFrameSent) != 0))
            {
                throw new WebSocketException(
                    WebSocketError.ConnectionClosed,
                    "Data frames can only be sent while the connection is Open.");
            }
        }

        private WebSocketException CreateClosedException()
        {
            var closeStatus = ReadCloseStatus();
            return new WebSocketException(
                WebSocketError.ConnectionClosed,
                "WebSocket connection is closed.",
                null,
                closeStatus?.Code,
                closeStatus?.Reason);
        }

        /// <summary>One frame for <see cref="WriteFrameLockedAsync"/>; no per-frame closure allocation.</summary>
        private readonly struct OutboundFrame
        {
            private OutboundFrame(
                WebSocketOpcode opcode,
                bool isFinal,
                ReadOnlyMemory<byte> payload,
                byte rsvBits,
                WebSocketCloseCode? closeCode,
                string closeReason)
            {
                Opcode = opcode;
                IsFinal = isFinal;
                Payload = payload;
                RsvBits = rsvBits;
                CloseCode = closeCode;
                CloseReason = closeReason;
            }

            public WebSocketOpcode Opcode { get; }
            public bool IsFinal { get; }
            public ReadOnlyMemory<byte> Payload { get; }
            public byte RsvBits { get; }
            public WebSocketCloseCode? CloseCode { get; }
            public string CloseReason { get; }

            public static OutboundFrame Data(WebSocketOpcode opcode, bool isFinal, ReadOnlyMemory<byte> payload, byte rsvBits)
            {
                return new OutboundFrame(opcode, isFinal, payload, rsvBits, null, null);
            }

            public static OutboundFrame Control(WebSocketOpcode opcode, ReadOnlyMemory<byte> payload)
            {
                return new OutboundFrame(opcode, isFinal: true, payload, 0, null, null);
            }

            /// <summary>A Close frame; a null code sends a Close without a body.</summary>
            public static OutboundFrame Close(WebSocketCloseCode? code, string reason)
            {
                return new OutboundFrame(WebSocketOpcode.Close, isFinal: true, ReadOnlyMemory<byte>.Empty, 0, code, reason);
            }

            public Task WriteAsync(WebSocketFrameWriter writer, Stream stream, CancellationToken ct)
            {
                if (Opcode == WebSocketOpcode.Close && CloseCode.HasValue)
                    return writer.WriteCloseAsync(stream, CloseCode.Value, CloseReason ?? string.Empty, ct);

                return writer.WriteFrameAsync(stream, Opcode, IsFinal, Payload, ct, RsvBits);
            }
        }

        /// <summary>
        /// Waits for space in the delivery queue when the application is not draining it. The socket is
        /// not read meanwhile (TCP backpressure), so the keep-alive loop must not treat the missing pong
        /// as a dead peer; it checks <c>_receiveParked</c> and <c>_receiveUnparkedTimestamp</c>.
        /// </summary>
        /// <returns>
        /// True when the message was enqueued. False when a local close started (#1123): the message was
        /// disposed here, so the loop goes on to the peer's Close instead of waiting for a reader.
        /// </returns>
        private async ValueTask<bool> EnqueueWhileParkedAsync(WebSocketMessage message, CancellationToken ct)
        {
            if (_localCloseStarted.Task.IsCompleted)
            {
                DiscardWhileClosing(message);
                return false;
            }

            Interlocked.Exchange(ref _receiveParked, 1);
            try
            {
                // Parked path only (the loop is blocked anyway): a local close that starts during the wait
                // cancels it. The queue does not take a message whose wait was canceled.
                using var parkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var enqueue = _receiveQueue.EnqueueAsync(message, parkCts.Token).AsTask();
                if (!enqueue.IsCompleted &&
                    await Task.WhenAny(enqueue, _localCloseStarted.Task).ConfigureAwait(false) != enqueue)
                {
                    parkCts.Cancel();
                }

                try
                {
                    await enqueue.ConfigureAwait(false);
                    return true;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    DiscardWhileClosing(message);
                    return false;
                }
            }
            finally
            {
                Interlocked.Exchange(ref _receiveUnparkedTimestamp, System.Diagnostics.Stopwatch.GetTimestamp());
                Interlocked.Exchange(ref _receiveParked, 0);
            }
        }

        private void DiscardWhileClosing(WebSocketMessage message)
        {
            message.Dispose();
            Interlocked.Increment(ref _closingDiscardedMessages);
        }

        private bool ReceiveLoopParkedSince(long timestamp)
        {
            return Volatile.Read(ref _receiveParked) != 0 ||
                Volatile.Read(ref _receiveUnparkedTimestamp) >= timestamp;
        }

        private const string IdleTimeoutCloseReason = "Idle timeout";

        /// <summary>
        /// Enforces <see cref="WebSocketConnectionOptions.IdleTimeout"/> on its own timer, whatever PingInterval is
        /// (#1137). Once no application message was sent or received for the timeout, a Close frame with 1001
        /// (Going Away) is sent and the connection is finalized with <see cref="WebSocketError.ConnectionClosed"/>;
        /// a Close that cannot be written within CloseHandshakeTimeout falls back to an abort.
        /// </summary>
        private async Task RunIdleTimeoutLoopAsync(CancellationToken ct)
        {
            var idleTimeout = _options.IdleTimeout;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var idleFor = ElapsedSinceStopwatch(
                        Volatile.Read(ref _lastApplicationMessageStopwatchTimestamp));
                    if (idleFor < idleTimeout)
                    {
                        await Task.Delay(ClampTimerDelay(idleTimeout - idleFor), ct).ConfigureAwait(false);
                        continue;
                    }

                    if (State != WebSocketState.Open)
                        break;

                    if (Volatile.Read(ref _receiveParked) != 0)
                    {
                        // Received messages wait for the application to read them: the connection is in use.
                        await Task.Delay(ClampTimerDelay(idleTimeout), ct).ConfigureAwait(false);
                        continue;
                    }

                    var idleError = new WebSocketException(
                        WebSocketError.ConnectionClosed,
                        "WebSocket idle timeout elapsed.",
                        null,
                        WebSocketCloseCode.GoingAway,
                        IdleTimeoutCloseReason);

                    await SendCloseAndFinalizeAsync(
                        new WebSocketCloseStatus(WebSocketCloseCode.GoingAway, IdleTimeoutCloseReason),
                        idleError,
                        ct).ConfigureAwait(false);
                    break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Expected during shutdown.
            }
            catch (Exception ex)
            {
                var wsEx = ex as WebSocketException ??
                    new WebSocketException(WebSocketError.ConnectionClosed, ex.Message, ex);

                FinalizeClose(new WebSocketCloseStatus(WebSocketCloseCode.AbnormalClosure), wsEx);
            }
        }

        // Task.Delay rejects delays above int.MaxValue milliseconds (about 24.8 days).
        private static TimeSpan ClampTimerDelay(TimeSpan delay)
        {
            return delay.TotalMilliseconds > int.MaxValue
                ? TimeSpan.FromMilliseconds(int.MaxValue)
                : delay;
        }

        private async Task RunKeepAliveLoopAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var dueIn = _options.PingInterval - ElapsedSinceStopwatch(
                        Volatile.Read(ref _lastActivityStopwatchTimestamp));
                    if (dueIn > TimeSpan.Zero)
                        await Task.Delay(dueIn, ct).ConfigureAwait(false);

                    if (State != WebSocketState.Open)
                        break;

                    if (Volatile.Read(ref _receiveParked) != 0)
                    {
                        // The application is applying backpressure; a pong could not be read anyway.
                        Interlocked.Increment(ref _keepAliveBackpressureSkips);
                        await Task.Delay(_options.PingInterval, ct).ConfigureAwait(false);
                        continue;
                    }

                    long pingCounter = Interlocked.Increment(ref _pingCounter);
                    long pingTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();

                    // #1130: published before the write, so a Pong that arrives while the write (or anything
                    // after it) is still running is matched to this Ping.
                    var ping = new KeepAlivePing(pingCounter, pingTimestamp);
                    Volatile.Write(ref _lastPing, ping);

                    bool pingWritten = false;
                    byte[] pingPayload = ByteArrayPool.Rent(8);
                    try
                    {
                        BinaryPrimitives.WriteUInt64BigEndian(
                            new Span<byte>(pingPayload, 0, 8),
                            unchecked((ulong)pingCounter));

                        try
                        {
                            pingWritten = await WriteKeepAlivePingAsync(
                                new ReadOnlyMemory<byte>(pingPayload, 0, 8),
                                pingTimestamp,
                                ct).ConfigureAwait(false);

                            if (pingWritten)
                            {
                                _metrics?.RecordFrameSent(CalculateFrameWireLength(8, masked: true));
                                _metrics?.RecordPingSent();
                            }
                        }
                        catch (Exception ex) when (
                            (ex is InvalidOperationException || ex is WebSocketException) &&
                            State != WebSocketState.Open)
                        {
                            // Closing or closed meanwhile: not a keep-alive failure.
                            break;
                        }
                    }
                    finally
                    {
                        // WriteKeepAlivePingAsync returns only once the write ended, so the payload is free.
                        ByteArrayPool.Return(pingPayload);

                        // A Ping that was never written gets no Pong: withdraw it unless a newer one replaced it.
                        if (!pingWritten)
                            Interlocked.CompareExchange(ref _lastPing, null, ping);
                    }

                    if (!pingWritten)
                        break;

                    // #1118: diagnostics are raised after the write's try blocks, never inside them.
                    TryPublishMetricsUpdate();

                    bool gotPong = await WaitForPeerLivenessAsync(pingTimestamp, ct).ConfigureAwait(false);
                    if (!gotPong)
                    {
                        if (ReceiveLoopParkedSince(pingTimestamp))
                        {
                            // The pong may sit unread behind backpressured data: not evidence of a dead peer.
                            Interlocked.Increment(ref _keepAliveBackpressureSkips);
                            continue;
                        }

                        var timeoutEx = new WebSocketException(
                            WebSocketError.PongTimeout,
                            "Pong timeout elapsed.");

                        FinalizeClose(new WebSocketCloseStatus(WebSocketCloseCode.AbnormalClosure), timeoutEx);
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Expected during shutdown.
            }
            catch (Exception ex)
            {
                var wsEx = ex as WebSocketException ??
                    new WebSocketException(WebSocketError.PongTimeout, ex.Message, ex);

                FinalizeClose(new WebSocketCloseStatus(WebSocketCloseCode.AbnormalClosure), wsEx);
            }
        }

        /// <summary>
        /// Writes the keep-alive Ping, bounded by PongTimeout (#1129): a Ping that cannot reach the wire within
        /// PongTimeout (the frame lock is held by a data write stalled on TCP backpressure, or the Ping write
        /// itself stalls) means the peer is not reading, so the connection is finalized with PongTimeout.
        /// Disposing the stream there faults the stalled write, which releases the frame lock and fails the
        /// stalled send. Returns false when the connection was finalized; it returns only after the write
        /// ended, so the caller may return the payload buffer.
        /// </summary>
        private async Task<bool> WriteKeepAlivePingAsync(ReadOnlyMemory<byte> payload, long pingTimestamp, CancellationToken ct)
        {
            var writeTask = WriteFrameLockedAsync(
                OutboundFrame.Control(WebSocketOpcode.Ping, payload),
                allowClosingState: false,
                applicationMessage: false,
                messageStarted: false,
                ct);

            var timeout = _options.PongTimeout;
            if (timeout > TimeSpan.Zero && !writeTask.IsCompleted)
            {
                long windowStart = pingTimestamp;
                while (!await CompletesWithinAsync(writeTask, timeout, ct).ConfigureAwait(false))
                {
                    if (ct.IsCancellationRequested)
                        break;

                    // A suspension during the window froze the write, not the peer: restart the deadline (#1132).
                    if (ApplicationResumedSince(windowStart))
                    {
                        windowStart = System.Diagnostics.Stopwatch.GetTimestamp();
                        Interlocked.Increment(ref _keepAliveLivenessExtensions);
                        continue;
                    }

                    // Grace re-check (#1132): after a resume the expired timer can run before the write completion.
                    Interlocked.Increment(ref _keepAlivePongGraceWaits);
                    if (await CompletesWithinAsync(writeTask, GetKeepAliveGracePeriod(), ct).ConfigureAwait(false))
                        break;

                    if (ApplicationResumedSince(windowStart))
                    {
                        windowStart = System.Diagnostics.Stopwatch.GetTimestamp();
                        Interlocked.Increment(ref _keepAliveLivenessExtensions);
                        continue;
                    }

                    if (ct.IsCancellationRequested)
                        break;

                    FinalizeClose(
                        new WebSocketCloseStatus(WebSocketCloseCode.AbnormalClosure),
                        new WebSocketException(
                            WebSocketError.PongTimeout,
                            "Keep-alive ping could not be written within the pong timeout; the peer is not reading."));

                    try
                    {
                        // The disposed stream faults the stalled write; observe it before the buffer is returned.
                        await writeTask.ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // The connection is already finalized with PongTimeout.
                    }

                    return false;
                }
            }

            await writeTask.ConfigureAwait(false);
            return true;
        }

        /// <summary>
        /// Waits for the Pong to a keep-alive Ping (RFC 6455 5.5.2). Any bytes read from the peer during a
        /// PongTimeout window count as liveness and extend the wait by another window (#1131): a Pong cannot
        /// interleave a frame in transit (5.4 interleaves control frames only between frames), so a large frame
        /// arriving over a slow link delays it. An application resume during a window restarts it, and a window
        /// that elapsed silently gets a bounded grace re-check before the peer is declared dead (#1132). A
        /// silent peer still ends after PongTimeout plus the grace period.
        /// </summary>
        private async Task<bool> WaitForPeerLivenessAsync(long pingTimestamp, CancellationToken ct)
        {
            var timeout = _options.PongTimeout;
            long windowStart = pingTimestamp;
            while (true)
            {
                if (await WaitForPongAfterAsync(pingTimestamp, timeout, ct).ConfigureAwait(false))
                    return true;

                // Shutdown is not a pong timeout: the caller's cancellation handler ends the loop.
                ct.ThrowIfCancellationRequested();

                if (PeerLivenessSince(windowStart))
                {
                    windowStart = System.Diagnostics.Stopwatch.GetTimestamp();
                    Interlocked.Increment(ref _keepAliveLivenessExtensions);
                    continue;
                }

                // Local backpressure: the caller forgives it without a grace wait.
                if (ReceiveLoopParkedSince(pingTimestamp))
                    return false;

                // WaitForPongAfterAsync treats a zero timeout as "pong checking disabled": skip a zero grace.
                Interlocked.Increment(ref _keepAlivePongGraceWaits);
                var grace = GetKeepAliveGracePeriod();
                if (grace > TimeSpan.Zero &&
                    await WaitForPongAfterAsync(pingTimestamp, grace, ct).ConfigureAwait(false))
                {
                    return true;
                }

                ct.ThrowIfCancellationRequested();
                if (!PeerLivenessSince(windowStart))
                    return false;

                windowStart = System.Diagnostics.Stopwatch.GetTimestamp();
                Interlocked.Increment(ref _keepAliveLivenessExtensions);
            }
        }

        private bool PeerLivenessSince(long timestamp)
        {
            var reader = Volatile.Read(ref _frameReader);
            return (reader != null && reader.LastBytesReceivedTimestamp >= timestamp) ||
                ApplicationResumedSince(timestamp);
        }

        private static bool ApplicationResumedSince(long timestamp)
        {
            return Interlocked.Read(ref s_applicationResumedTimestamp) >= timestamp;
        }

        private TimeSpan GetKeepAliveGracePeriod()
        {
            var overridden = KeepAliveGracePeriodOverride;
            if (overridden.HasValue)
                return overridden.Value;

            var pongTimeout = _options.PongTimeout;
            return pongTimeout < WebSocketConstants.KeepAliveTimeoutGracePeriod
                ? pongTimeout
                : WebSocketConstants.KeepAliveTimeoutGracePeriod;
        }

        /// <summary>
        /// True when <paramref name="task"/> completed within <paramref name="timeout"/>; false on timeout or when
        /// <paramref name="ct"/> was cancelled first. Never throws for the task's own fault (the caller awaits it).
        /// </summary>
        private static async Task<bool> CompletesWithinAsync(Task task, TimeSpan timeout, CancellationToken ct)
        {
            if (task.IsCompleted)
                return true;

            if (timeout <= TimeSpan.Zero)
                return false;

            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var delay = Task.Delay(timeout, delayCts.Token);
            var first = await Task.WhenAny(task, delay).ConfigureAwait(false);
            delayCts.Cancel();
            return ReferenceEquals(first, task);
        }

        private async Task<bool> WaitForPongAfterAsync(long pingTimestamp, TimeSpan timeout, CancellationToken ct)
        {
            if (timeout <= TimeSpan.Zero)
                return true;

            if (Volatile.Read(ref _lastPongTimestamp) >= pingTimestamp)
                return true;

            var waiter = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            Interlocked.Exchange(ref _pongWaiter, waiter);

            if (Volatile.Read(ref _lastPongTimestamp) >= pingTimestamp)
            {
                Interlocked.CompareExchange(ref _pongWaiter, null, waiter);
                return true;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            try
            {
                await AwaitWithCancellation(waiter.Task, timeoutCts.Token).ConfigureAwait(false);
                return Volatile.Read(ref _lastPongTimestamp) >= pingTimestamp;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return Volatile.Read(ref _lastPongTimestamp) >= pingTimestamp;
            }
            finally
            {
                Interlocked.CompareExchange(ref _pongWaiter, null, waiter);
            }
        }
    }
}
