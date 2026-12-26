using System;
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

            return _sendPipeline.SendMessageAsync(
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
                return _sendPipeline.SendMessageAsync(WebSocketOpcode.Text, utf8Payload, ct);

            byte[] pooledPayload = ByteArrayPool.Rent(utf8Payload.Length);
            utf8Payload.CopyTo(pooledPayload);
            return _sendPipeline.SendMessageAsync(
                WebSocketOpcode.Text,
                new ReadOnlyMemory<byte>(pooledPayload, 0, utf8Payload.Length),
                ct,
                pooledPayload);
        }

        public Task SendBinaryAsync(ReadOnlyMemory<byte> payload, CancellationToken ct)
        {
            return _sendPipeline.SendMessageAsync(WebSocketOpcode.Binary, payload, ct);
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
                var closeStatus = _close.ReadStatus();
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

            await _close.CloseAsync(code, reason, ct).ConfigureAwait(false);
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
                    await _close.AwaitServerTransportCloseAsync(ct).ConfigureAwait(false);

                var finalStatus = _close.ReadStatus() ?? new WebSocketCloseStatus(WebSocketCloseCode.NormalClosure);
                FinalizeClose(finalStatus, null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Expected during close/dispose.
            }
            catch (WebSocketProtocolException ex)
            {
                await _close.FailAsync(ex, ct).ConfigureAwait(false);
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

                await _close.FailAsync(protocolEx, ct).ConfigureAwait(false);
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
                    await _sendPipeline.SendControlFrameAsync(
                        WebSocketOpcode.Pong,
                        frame.Payload,
                        allowClosingState: true,
                        ct).ConfigureAwait(false);

                    TryPublishMetricsUpdate();
                    return false;
                }

                if (frame.Opcode == WebSocketOpcode.Pong)
                {
                    _keepAlive.OnPong(frame.Payload);
                    TryPublishMetricsUpdate();
                    return false;
                }

                if (frame.Opcode == WebSocketOpcode.Close)
                {
                    await _close.AnswerPeerCloseAsync(frame.Payload, ct).ConfigureAwait(false);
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

        /// <summary>
        /// None/Connecting is a usage error (InvalidOperationException). A connection that is closing or
        /// closed fails sends with <see cref="WebSocketException"/>, whichever side of a concurrent abort,
        /// pong timeout or close the send lands on (#84).
        /// </summary>
        internal void ThrowIfCannotSend(bool allowClosingState)
        {
            var state = State;
            if (state == WebSocketState.None || state == WebSocketState.Connecting)
                throw new InvalidOperationException("Cannot send in state " + state + ".");

            if (state == WebSocketState.Closed)
                throw CreateClosedException();

            if (!allowClosingState &&
                (state != WebSocketState.Open || _close.CloseFrameSent))
            {
                throw new WebSocketException(
                    WebSocketError.ConnectionClosed,
                    "Data frames can only be sent while the connection is Open.");
            }
        }

        internal WebSocketException CreateClosedException()
        {
            var closeStatus = _close.ReadStatus();
            return new WebSocketException(
                WebSocketError.ConnectionClosed,
                "WebSocket connection is closed.",
                null,
                closeStatus?.Code,
                closeStatus?.Reason);
        }

        /// <summary>
        /// Waits for space in the delivery queue when the application is not draining it. The socket is
        /// not read meanwhile (TCP backpressure), so the keep-alive monitor is told about the wait and does not treat
        /// the missing pong as a dead peer.
        /// </summary>
        /// <returns>
        /// True when the message was enqueued. False when a local close started (#1123): the message was
        /// disposed here, so the loop goes on to the peer's Close instead of waiting for a reader.
        /// </returns>
        private async ValueTask<bool> EnqueueWhileParkedAsync(WebSocketMessage message, CancellationToken ct)
        {
            if (_close.LocalCloseStarted.IsCompleted)
            {
                DiscardWhileClosing(message);
                return false;
            }

            _keepAlive.OnReceiveParked();
            try
            {
                // Parked path only (the loop is blocked anyway): a local close that starts during the wait
                // cancels it. The queue does not take a message whose wait was canceled.
                using var parkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var enqueue = _receiveQueue.EnqueueAsync(message, parkCts.Token).AsTask();
                if (!enqueue.IsCompleted &&
                    await Task.WhenAny(enqueue, _close.LocalCloseStarted).ConfigureAwait(false) != enqueue)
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
                _keepAlive.OnReceiveUnparked();
            }
        }

        private void DiscardWhileClosing(WebSocketMessage message)
        {
            message.Dispose();
            Interlocked.Increment(ref _closingDiscardedMessages);
        }
    }
}
