using System;
using System.Buffers;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.WebSocket
{
    /// <summary>
    /// The outbound half of a <see cref="WebSocketConnection"/>: message and frame ordering, fragmentation, and the
    /// frame and byte counts the metrics report. State, teardown and the extensions stay with the connection; each
    /// send holds one of its resource references, so <c>FinalizeClose</c> on another thread never disposes the frame
    /// writer or the extensions under it (#84).
    /// </summary>
    internal sealed class WebSocketSendPipeline
    {
        private readonly WebSocketConnection _connection;

        // Frame-level lock: serialises every frame written through the shared, non-thread-safe frame writer.
        // Data messages take it per fragment so ping/pong frames can go between fragments (RFC 6455 5.4,
        // #86). Never disposed: a racing holder or waiter must still be able to release or acquire it (#84).
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);

        // Message-level lock, taken before _sendLock: one data message at a time (fragments of two messages
        // must not interleave, RFC 6455 5.4), and the Close frame never splits a message (5.5.1).
        private readonly SemaphoreSlim _messageLock = new SemaphoreSlim(1, 1);

        // Set once by Open, before the connection leaves Connecting.
        private WebSocketConnectionOptions _options;

        // Used under _sendLock; taken by ReleaseWriter once the last resource reference is gone.
        private WebSocketFrameWriter _frameWriter;

        // Interlocked owned; test observation only.
        private int _controlFramesWaiting;

        // Frames and wire bytes of the message being sent. Owned by the holder of _messageLock: a control frame
        // that goes out between two fragments does not touch them.
        private int _messageFrames;
        private long _messageBytes;

        internal WebSocketSendPipeline(WebSocketConnection connection)
        {
            _connection = connection;
        }

        /// <summary>Number of control frames waiting for the frame lock (test observation, #86).</summary>
        internal int ControlFramesWaiting => Volatile.Read(ref _controlFramesWaiting);

        /// <summary>Called once by ConnectAsync, before anything can be sent.</summary>
        internal void Open(WebSocketConnectionOptions options)
        {
            _options = options;
            _frameWriter = new WebSocketFrameWriter();
        }

        /// <summary>Takes the frame writer out for disposal; called by the last resource release.</summary>
        internal WebSocketFrameWriter ReleaseWriter()
        {
            return Interlocked.Exchange(ref _frameWriter, null);
        }

        /// <summary>
        /// Sends a Ping or Pong. Takes only the frame lock, so it goes out between the fragments of a large in-flight
        /// message instead of waiting for all of it (RFC 6455 section 5.4, #86). The caller publishes the metrics.
        /// </summary>
        internal Task SendControlFrameAsync(
            WebSocketOpcode opcode,
            ReadOnlyMemory<byte> payload,
            bool allowClosingState,
            CancellationToken ct)
        {
            return WriteFrameLockedAsync(
                OutboundFrame.Control(opcode, payload),
                allowClosingState,
                applicationMessage: false,
                messageStarted: false,
                ct);
        }

        /// <summary>
        /// Writes the Close of a failed extension negotiation: ConnectAsync is still the only user of the stream, so it
        /// takes no lock, and there are no metrics yet.
        /// </summary>
        internal Task WriteHandshakeCloseAsync(
            Stream stream,
            WebSocketCloseCode code,
            string reason,
            CancellationToken ct)
        {
            var writer = _frameWriter;
            return writer == null ? Task.CompletedTask : writer.WriteCloseAsync(stream, code, reason, ct);
        }

        /// <summary>Sends the Close frame; a null <paramref name="code"/> sends one without a body.</summary>
        internal async Task SendCloseAsync(WebSocketCloseCode? code, string reason, CancellationToken ct)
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

            _connection.TryPublishMetricsUpdate();
        }

        /// <summary>
        /// Sends one message. <paramref name="pooledPayload"/>, when given, is the pooled buffer behind
        /// <paramref name="payload"/>: it is owned from here on and returned once, when the send is over.
        /// </summary>
        internal async Task SendMessageAsync(
            WebSocketOpcode opcode,
            ReadOnlyMemory<byte> payload,
            CancellationToken ct,
            byte[] pooledPayload = null)
        {
            try
            {
                _connection.ThrowIfDisposed();
                _connection.ThrowIfCannotSend(allowClosingState: false);

                // The caller token may cancel the wait for the message lock and anything before the first byte.
                await _messageLock.WaitAsync(ct).ConfigureAwait(false);
                bool resourcesHeld = false;
                bool publishDue;
                try
                {
                    _connection.ThrowIfCannotSend(allowClosingState: false);

                    if (!_connection.TryAcquireResources())
                        throw _connection.CreateClosedException();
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
                        _connection.FinalizeClose(new WebSocketCloseStatus(WebSocketCloseCode.AbnormalClosure), extensionFailure);
                        throw;
                    }

                    var wsEx = new WebSocketException(
                        WebSocketError.SendFailed,
                        "Unexpected error while sending message; the connection was aborted.",
                        ex);
                    _connection.FinalizeClose(new WebSocketCloseStatus(WebSocketCloseCode.AbnormalClosure), wsEx);
                    throw wsEx;
                }
                finally
                {
                    if (resourcesHeld)
                        _connection.ReleaseResources();

                    _messageLock.Release();
                }

                // #1118: raised after the message lock is released and outside the send's failure handling, so a slow
                // handler holds no other sender and a handler cannot turn a sent message into a failed send.
                if (publishDue)
                    _connection.TryPublishMetricsUpdate();
            }
            finally
            {
                if (pooledPayload != null)
                    ByteArrayPool.Return(pooledPayload);
            }
        }

        /// <summary>Writes and counts one message.</summary>
        /// <returns>True when a metrics snapshot is due; the caller publishes it once it holds no lock.</returns>
        private async Task<bool> WriteMessageWithExtensionsAsync(
            WebSocketOpcode opcode,
            ReadOnlyMemory<byte> payload,
            CancellationToken ct)
        {
            ReadOnlyMemory<byte> transformedPayload = payload;
            IMemoryOwner<byte> currentOwner = null;
            byte rsvBits = 0;
            bool sent = false;

            try
            {
                for (int i = 0; i < _connection.ActiveExtensions.Count; i++)
                {
                    var extension = _connection.ActiveExtensions[i];
                    if (extension == null)
                        continue;

                    var transformed = extension.TransformOutbound(transformedPayload, opcode, out byte extensionRsvBits);
                    if (transformed != null)
                    {
                        // Owned before the checks below, so a rejected transform is disposed too.
                        var previousOwner = currentOwner;
                        currentOwner = transformed;
                        previousOwner?.Dispose();
                        transformedPayload = transformed.Memory;
                    }

                    if ((extensionRsvBits & ~extension.RsvBitMask) != 0)
                    {
                        throw new WebSocketException(
                            WebSocketError.ProtocolViolation,
                            "Extension attempted to set RSV bits outside its declared mask.");
                    }

                    if ((rsvBits & extensionRsvBits) != 0)
                    {
                        throw new WebSocketException(
                            WebSocketError.ProtocolViolation,
                            "Multiple extensions attempted to set overlapping RSV bits.");
                    }

                    rsvBits |= extensionRsvBits;
                }

                _messageFrames = 0;
                _messageBytes = 0;
                await WriteMessageFramesAsync(opcode, transformedPayload, rsvBits, ct).ConfigureAwait(false);
                sent = true;

                var metrics = _connection.MetricsCollector;
                if (metrics == null)
                    return false;

                // One locked call per message (#1156). The MetricsUpdated raise follows in SendMessageAsync, after
                // the message lock is released (#1118).
                bool compressed = _connection.IsCompressionRsvBitSet(rsvBits);
                return metrics.RecordMessageSent(
                    _messageFrames,
                    _messageBytes,
                    compressed ? payload.Length : 0,
                    compressed ? transformedPayload.Length : 0,
                    _options.MetricsUpdateMessageInterval,
                    _options.MetricsUpdateInterval);
            }
            finally
            {
                currentOwner?.Dispose();

                // A later extension may fail this send and leave the connection open (IWebSocketExtension), after
                // permessage-deflate already took the message into its window (#1097).
                if (!sent)
                    DropCompressionWindow();
            }
        }

        private void DropCompressionWindow()
        {
            for (int i = 0; i < _connection.ActiveExtensions.Count; i++)
            {
                if (_connection.ActiveExtensions[i] is PerMessageDeflateExtension deflate)
                    deflate.DropOutboundWindow();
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
            bool committed = _connection.ActiveExtensions.Count > 0;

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

                _connection.ThrowIfCannotSend(allowClosingState);

                if (!_connection.TryAcquireResources())
                    throw _connection.CreateClosedException();
                resourcesHeld = true;

                var stream = _connection.TransportStream;
                var writer = Volatile.Read(ref _frameWriter);
                if (stream == null || writer == null)
                {
                    throw new WebSocketException(WebSocketError.ConnectionClosed, "WebSocket stream is unavailable.");
                }

                ct.ThrowIfCancellationRequested();
                writeStarted = true;
                await frame.WriteAsync(writer, stream, ct).ConfigureAwait(false);
                _connection.TouchActivity(applicationMessage);
                CountWrittenFrame(applicationMessage);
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

                _connection.FinalizeClose(new WebSocketCloseStatus(WebSocketCloseCode.AbnormalClosure), wsEx);

                // Control-frame callers (close handshake timeout, keep-alive shutdown) handle cancellation.
                if (ex is OperationCanceledException && !applicationMessage)
                    throw;

                throw wsEx;
            }
            finally
            {
                if (resourcesHeld)
                    _connection.ReleaseResources();

                if (lockHeld)
                    _sendLock.Release();
            }
        }

        /// <summary>
        /// Counts the frame just written with the length the writer reports; the frame lock and a resource reference
        /// are still held, so the writer is there and holds that frame's length. A control frame is recorded at once;
        /// a data frame adds to its message, which is recorded whole in one locked call (#1156).
        /// </summary>
        private void CountWrittenFrame(bool applicationMessage)
        {
            long frameLength = _frameWriter.LastFrameLength;
            if (applicationMessage)
            {
                _messageFrames++;
                _messageBytes += frameLength;
            }
            else
            {
                _connection.MetricsCollector?.RecordFrameSent(frameLength);
            }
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
    }
}
